using System.Text.Json;
using IBS.DataAccess.MSAP.Repository.IRepository;
using IBS.Models.MSAP;
using IBS.Models.MSAP.Enums;
using IBS.Models.MSAP.ViewModels;
using IBS.Utility.MSAP.Constants;
using IBS.Utility.MSAP.Helpers;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IBS.Services.MSAP
{
    public class VesselScheduleService(
        IUnitOfWork unitOfWork,
        CustomerOrderSlipService customerOrderSlipService,
        ILogger<VesselScheduleService> logger) : IVesselScheduleService
    {
        public async Task<ServiceResult<VesselScheduleBoardViewModel>> GetCalendarAsync(VesselScheduleBoardViewModel filters, CancellationToken ct = default)
        {
            var gridStart = filters.Date.AddDays(-(int)filters.Date.DayOfWeek);
            var gridEnd = gridStart.AddDays(42);
            var rangeStart = filters.SelectedDate?.Date ?? gridStart;
            var rangeEndExclusive = (filters.SelectedEndDate?.Date ?? rangeStart).AddDays(1);
            var queryStart = rangeStart < gridStart ? rangeStart : gridStart;
            var queryEnd = rangeEndExclusive > gridEnd ? rangeEndExclusive : gridEnd;
            var portId = filters.PortId;
            var terminalId = filters.TerminalId;
            var search = filters.Search;
            var status = filters.Status;
            var schedules = (await GetSchedulesAsync(queryStart, queryEnd, ct)).ToList();
            var ports = (await unitOfWork.Port.GetAllAsync(null, ct)).OrderBy(p => p.PortName).ToList();
            if (portId.HasValue && ports.All(p => p.PortId != portId))
            {
                return ServiceResult<VesselScheduleBoardViewModel>.Failure("Choose a valid port.", ServiceResultStatus.ValidationError);
            }
            var terminals = (await unitOfWork.Terminal.GetAllAsync(t => !portId.HasValue || t.PortId == portId, ct))
                .OrderBy(t => t.TerminalName).ToList();
            if (terminalId.HasValue && terminals.All(t => t.TerminalId != terminalId))
            {
                terminalId = null;
            }
            var viewMode = filters.ViewMode?.ToLowerInvariant() switch
            {
                "list" => "list",
                "tugboats" => "tugboats",
                _ => "calendar"
            };
            var board = new VesselScheduleBoardViewModel
            {
                Date = filters.Date,
                SelectedDate = filters.SelectedDate,
                SelectedEndDate = filters.SelectedEndDate,
                PortId = portId,
                TerminalId = terminalId,
                Search = search?.Trim(),
                Status = status,
                ViewMode = viewMode,
                Triage = filters.Triage?.Trim().ToLowerInvariant(),
                Schedules = schedules,
                Tugboats = (await unitOfWork.Tugboat.GetAllAsync(null, ct)).OrderBy(t => t.TugboatName).ToList(),
                Ports = ports.Select(p => new SelectListItem(p.PortName, p.PortId.ToString())).ToList(),
                Terminals = terminals.Select(t => new SelectListItem(t.TerminalName, t.TerminalId.ToString())).ToList(),
                LocationHeading = $"{ports.FirstOrDefault(p => p.PortId == portId)?.PortName ?? "All ports"} / {terminals.FirstOrDefault(t => t.TerminalId == terminalId)?.TerminalName ?? "All terminals"}"
            };
            await MarkConflictsAsync(board, queryStart, queryEnd, ct);
            board.TugBookings = schedules.Where(s => s.Status != MsapConstants.VesselScheduleStatus.Cancelled).ToList();
            var matchingTugIds = board.Tugboats.Where(t => t.TugboatName.Contains(board.Search ?? "", StringComparison.OrdinalIgnoreCase)
                || t.TugboatNumber.Contains(board.Search ?? "", StringComparison.OrdinalIgnoreCase)).Select(t => t.TugboatId).ToHashSet();
            board.Schedules = schedules.Where(s => MatchesBoardFilters(s, portId, terminalId, status, board.Search, matchingTugIds)).ToList();

            if (viewMode == "list" || !string.IsNullOrEmpty(board.Search))
            {
                var crossQuery = unitOfWork.VesselSchedule.GetAllQuery()
                    .AsNoTracking()
                    .Include(s => s.Customer)
                    .Include(s => s.CustomerOrderSlip)
                    .Include(s => s.Vessel)
                    .Include(s => s.Port)
                    .Include(s => s.Terminal)
                    .Include(s => s.ServiceEntries)
                        .ThenInclude(e => e.Tugboat)
                    .Include(s => s.ServiceEntries)
                        .ThenInclude(e => e.Service)
                    .AsQueryable();

                if (portId.HasValue)
                {
                    crossQuery = crossQuery.Where(s => s.PortId == portId.Value);
                }
                if (terminalId.HasValue)
                {
                    crossQuery = crossQuery.Where(s => s.TerminalId == terminalId.Value);
                }
                if (!string.IsNullOrEmpty(status))
                {
                    crossQuery = crossQuery.Where(s => s.Status == status);
                }

                if (string.IsNullOrEmpty(board.Search))
                {
                    board.AllMatchingTotalCount = await crossQuery.CountAsync(ct);
                    board.AllMatchingSchedules = await crossQuery
                        .OrderByDescending(s => s.PlannedStart)
                        .Take(100)
                        .ToListAsync(ct);
                }
                else
                {
                    var allFiltered = (await crossQuery
                            .OrderByDescending(s => s.PlannedStart)
                            .ToListAsync(ct))
                        .Where(s => MatchesBoardFilters(s, portId, terminalId, status, board.Search, matchingTugIds))
                        .ToList();
                    board.AllMatchingTotalCount = allFiltered.Count;
                    board.AllMatchingSchedules = allFiltered.Take(100).ToList();
                }
            }

            await PopulateOperationalMetadataAsync(board, ct);
            board.InitialDaySummaries = BuildDaySummaries(board.Schedules, board.ConflictsByDay, queryStart, queryEnd);

            return ServiceResult<VesselScheduleBoardViewModel>.Success(board);
        }

        public async Task<Dictionary<string, CalendarDaySummaryItem>> GetCalendarSummaryAsync(
            DateTime from,
            DateTime to,
            int? portId = null,
            int? terminalId = null,
            string? status = null,
            string? search = null,
            CancellationToken ct = default)
        {
            var rangeStart = from.Date;
            var rangeEnd = to.Date > rangeStart.AddDays(370) ? rangeStart.AddDays(370) : to.Date;
            if (rangeEnd <= rangeStart)
            {
                rangeEnd = rangeStart.AddDays(1);
            }

            var trimmedSearch = search?.Trim();
            var schedules = (await GetSchedulesAsync(rangeStart, rangeEnd, ct)).ToList();
            var tugboats = (await unitOfWork.Tugboat.GetAllAsync(null, ct)).ToList();
            var matchingTugIds = string.IsNullOrEmpty(trimmedSearch)
                ? new HashSet<int>()
                : tugboats.Where(t => t.TugboatName.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase)
                    || t.TugboatNumber.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase))
                    .Select(t => t.TugboatId)
                    .ToHashSet();

            var filtered = schedules
                .Where(s => MatchesBoardFilters(s, portId, terminalId, status, trimmedSearch, matchingTugIds))
                .ToList();

            var tempBoard = new VesselScheduleBoardViewModel
            {
                Schedules = filtered,
                Tugboats = tugboats
            };
            await MarkConflictsAsync(tempBoard, rangeStart, rangeEnd, ct);

            return BuildDaySummaries(filtered, tempBoard.ConflictsByDay, rangeStart, rangeEnd);
        }

        private static Dictionary<string, CalendarDaySummaryItem> BuildDaySummaries(
            IReadOnlyCollection<VesselSchedule> schedules,
            IReadOnlyDictionary<DateTime, HashSet<int>> conflictsByDay,
            DateTime from,
            DateTime to)
        {
            var result = new Dictionary<string, CalendarDaySummaryItem>(StringComparer.Ordinal);
            for (var day = from.Date; day < to.Date; day = day.AddDays(1))
            {
                var dayEntries = schedules.Where(s => s.PlannedStart < day.AddDays(1) && s.PlannedEnd > day).ToList();
                var dayConflicts = conflictsByDay.GetValueOrDefault(day);
                var overlapCount = dayConflicts == null
                    ? 0
                    : dayEntries.Count(s => dayConflicts.Contains(s.VesselScheduleId));

                if (dayEntries.Count == 0 && overlapCount == 0)
                {
                    continue;
                }

                var shortTugs = dayEntries.Count(s =>
                {
                    if (s.Status == MsapConstants.VesselScheduleStatus.Cancelled)
                    {
                        return false;
                    }
                    var tugs = ParseTugboatIds(s.AssignedTugboatIds);
                    return tugs.Count < s.RequiredTugCount;
                });

                var key = day.ToString("yyyy-MM-dd");
                result[key] = new CalendarDaySummaryItem
                {
                    Date = key,
                    Total = dayEntries.Count,
                    Tentative = dayEntries.Count(s => s.Status == MsapConstants.VesselScheduleStatus.Tentative),
                    Confirmed = dayEntries.Count(s => s.Status is MsapConstants.VesselScheduleStatus.Confirmed or MsapConstants.VesselScheduleStatus.InProgress),
                    Completed = dayEntries.Count(s => s.Status == MsapConstants.VesselScheduleStatus.Completed),
                    Overlaps = overlapCount,
                    ShortTugs = shortTugs
                };
            }

            return result;
        }

        private async Task PopulateOperationalMetadataAsync(VesselScheduleBoardViewModel board, CancellationToken ct)
        {
            var targetSchedules = board.Schedules
                .Concat(board.AllMatchingSchedules)
                .DistinctBy(s => s.VesselScheduleId)
                .ToList();
            if (targetSchedules.Count == 0)
            {
                return;
            }

            var now = DateTimeHelper.GetCurrentPhilippineTime();
            var cosIds = targetSchedules
                .Where(s => s.CustomerOrderSlipId.HasValue)
                .Select(s => s.CustomerOrderSlipId!.Value)
                .Distinct()
                .ToList();
            var entryIds = targetSchedules
                .SelectMany(s => s.ServiceEntries ?? [])
                .Select(e => e.VesselScheduleServiceEntryId)
                .Where(id => id > 0)
                .Distinct()
                .ToList();

            var ticketList = (cosIds.Count > 0 || entryIds.Count > 0)
                ? await unitOfWork.DispatchTicket.GetAllQuery()
                    .AsNoTracking()
                    .Where(t => t.Status != MsapConstants.DispatchTicketStatus.Deleted
                        && ((t.CustomerOrderSlipId.HasValue && cosIds.Contains(t.CustomerOrderSlipId.Value))
                            || (t.VesselScheduleServiceEntryId.HasValue && entryIds.Contains(t.VesselScheduleServiceEntryId.Value))))
                    .Select(t => new
                    {
                        t.DispatchTicketId,
                        t.CustomerOrderSlipId,
                        t.VesselScheduleServiceEntryId,
                        t.DispatchNumber,
                        t.TugBoatId,
                        t.ServiceId,
                        t.Status,
                        t.DateLeft,
                        t.TimeLeft,
                        t.DateArrived,
                        t.TimeArrived
                    })
                    .ToListAsync(ct)
                : [];

            var rateCandidates = targetSchedules
                .Where(s => s.Status is not (MsapConstants.VesselScheduleStatus.Completed or MsapConstants.VesselScheduleStatus.Cancelled)
                    && s.CustomerId is > 0)
                .ToList();
            var custIds = rateCandidates.Select(s => s.CustomerId!.Value).Distinct().ToList();
            var termIds = rateCandidates.Select(s => s.TerminalId).Distinct().ToList();
            var svcIds = rateCandidates
                .SelectMany(s => s.ServiceEntries ?? [])
                .Where(e => !e.CancelledAt.HasValue
                    && e.ManualTariffRate is not > 0
                    && !MsapConstants.IsWateringService(e.Service?.ServiceNumber))
                .Select(e => e.ServiceId)
                .Distinct()
                .ToList();

            var tariffRows = (custIds.Count > 0 && termIds.Count > 0 && svcIds.Count > 0)
                ? await unitOfWork.TariffTable.GetAllQuery()
                    .AsNoTracking()
                    .Where(t => custIds.Contains(t.CustomerId)
                        && termIds.Contains(t.TerminalId)
                        && svcIds.Contains(t.ServiceId)
                        && t.PortId == t.Terminal.PortId
                        && t.ApprovedAt != null
                        && t.Dispatch > 0)
                    .Select(t => new { t.CustomerId, t.TerminalId, t.ServiceId, t.AsOfDate, t.VesselType })
                    .ToListAsync(ct)
                : [];

            foreach (var schedule in targetSchedules)
            {
                var assignedTugs = ParseTugboatIds(schedule.AssignedTugboatIds);
                var activeEntries = (schedule.ServiceEntries ?? []).Where(e => !e.CancelledAt.HasValue).ToList();
                var activeEntryIdSet = activeEntries.Select(e => e.VesselScheduleServiceEntryId).ToHashSet();

                var matchingTickets = ticketList
                    .Where(t => (schedule.CustomerOrderSlipId.HasValue && t.CustomerOrderSlipId == schedule.CustomerOrderSlipId.Value)
                        || (t.VesselScheduleServiceEntryId.HasValue && activeEntryIdSet.Contains(t.VesselScheduleServiceEntryId.Value)))
                    .ToList();

                var ticketBriefs = matchingTickets.Select(t => new ScheduleTicketBrief
                {
                    EntryId = t.VesselScheduleServiceEntryId,
                    TugboatId = t.TugBoatId,
                    ServiceId = t.ServiceId,
                    DispatchNumber = t.DispatchNumber,
                    Status = t.Status,
                    IsComplete = t.DateLeft.HasValue && t.TimeLeft.HasValue && t.DateArrived.HasValue && t.TimeArrived.HasValue
                        && t.DateArrived.Value.ToDateTime(t.TimeArrived.Value) > t.DateLeft.Value.ToDateTime(t.TimeLeft.Value)
                }).ToList();

                var hasMissingRates = false;
                if (schedule.Status is not (MsapConstants.VesselScheduleStatus.Completed or MsapConstants.VesselScheduleStatus.Cancelled)
                    && schedule.CustomerId is > 0 && activeEntries.Count > 0)
                {
                    var plannedDate = DateOnly.FromDateTime(schedule.PlannedStart);
                    var normalizedVesselType = MsapConstants.NormalizeTariffVesselType(schedule.Vessel?.VesselType ?? schedule.VesselType);
                    foreach (var entry in activeEntries)
                    {
                        if (entry.ManualTariffRate is > 0 || MsapConstants.IsWateringService(entry.Service?.ServiceNumber))
                        {
                            continue;
                        }
                        var hasTableRate = tariffRows.Any(r => r.CustomerId == schedule.CustomerId.Value
                            && r.TerminalId == schedule.TerminalId
                            && r.ServiceId == entry.ServiceId
                            && r.AsOfDate <= plannedDate
                            && (r.VesselType == null || (normalizedVesselType != null && r.VesselType == normalizedVesselType)));
                        if (!hasTableRate)
                        {
                            hasMissingRates = true;
                            break;
                        }
                    }
                }

                var hasOverlap = board.ConflictReasonsBySchedule.TryGetValue(schedule.VesselScheduleId, out var reasons) && reasons.Count > 0;
                var isPendingReview = schedule.Status == MsapConstants.VesselScheduleStatus.Tentative
                    || !schedule.CustomerOrderSlipId.HasValue
                    || schedule.ApprovedRevision != schedule.Revision;
                var isReapproval = isPendingReview && schedule.ApprovedRevision.HasValue;
                var needsTugs = schedule.Status != MsapConstants.VesselScheduleStatus.Cancelled
                    && assignedTugs.Count < schedule.RequiredTugCount;
                var loggedCount = ticketBriefs.Count(t => t.IsComplete);
                var expectedCount = activeEntries.Count;
                var hasMissingTickets = schedule.Status is not (MsapConstants.VesselScheduleStatus.Completed or MsapConstants.VesselScheduleStatus.Cancelled)
                    && schedule.CustomerOrderSlipId.HasValue
                    && schedule.ApprovedRevision == schedule.Revision
                    && schedule.PlannedStart <= now
                    && expectedCount > 0
                    && loggedCount < expectedCount;

                string stageKey;
                string stageLabel;
                string stageBadgeClass;

                if (schedule.Status == MsapConstants.VesselScheduleStatus.Cancelled)
                {
                    stageKey = "cancelled";
                    stageLabel = "Cancelled";
                    stageBadgeClass = "status-closed";
                }
                else if (schedule.Status == MsapConstants.VesselScheduleStatus.Completed)
                {
                    stageKey = "completed";
                    stageLabel = MsapConstants.VesselScheduleStatus.GetDisplayName(schedule.Status);
                    stageBadgeClass = "status-open";
                }
                else if (needsTugs)
                {
                    stageKey = "needs-tugs";
                    stageLabel = "Needs Tugs";
                    stageBadgeClass = "status-approval";
                }
                else if (isPendingReview)
                {
                    stageKey = hasMissingRates ? "rate-missing" : (isReapproval ? "pending-reapproval" : "pending-review");
                    stageLabel = hasMissingRates ? "Rate Missing" : (isReapproval ? "Pending Reapproval" : "Pending Review");
                    stageBadgeClass = hasMissingRates ? "status-error" : "status-tariff";
                }
                else if (hasMissingTickets)
                {
                    stageKey = "missing-tickets";
                    stageLabel = $"Missing Tickets ({loggedCount}/{expectedCount})";
                    stageBadgeClass = "status-approval";
                }
                else if (schedule.Status == MsapConstants.VesselScheduleStatus.InProgress)
                {
                    stageKey = "scheduled";
                    stageLabel = "In Progress";
                    stageBadgeClass = "status-confirmed";
                }
                else
                {
                    stageKey = "scheduled";
                    stageLabel = "Scheduled";
                    stageBadgeClass = "status-confirmed";
                }

                board.OpsMetaBySchedule[schedule.VesselScheduleId] = new VesselScheduleOpsMeta
                {
                    StageKey = stageKey,
                    StageLabel = stageLabel,
                    StageBadgeClass = stageBadgeClass,
                    AssignedTugCount = assignedTugs.Count,
                    RequiredTugCount = schedule.RequiredTugCount,
                    ActiveServiceCount = expectedCount,
                    LoggedTicketCount = loggedCount,
                    HasMissingTickets = hasMissingTickets,
                    HasMissingRates = hasMissingRates,
                    HasOverlap = hasOverlap,
                    TicketSummaries = ticketBriefs
                };
            }
        }

        private static List<int> ParseTugboatIds(string? assignedTugboatIds)
        {
            if (string.IsNullOrWhiteSpace(assignedTugboatIds))
            {
                return [];
            }
            try
            {
                return (JsonSerializer.Deserialize<List<int>>(assignedTugboatIds) ?? []).Distinct().ToList();
            }
            catch (JsonException)
            {
                return [];
            }
        }

        private static bool MatchesBoardFilters(
            VesselSchedule s,
            int? portId,
            int? terminalId,
            string? status,
            string? search,
            HashSet<int> matchingTugIds)
        {
            if (portId.HasValue && s.PortId != portId)
            {
                return false;
            }
            if (terminalId.HasValue && s.TerminalId != terminalId)
            {
                return false;
            }
            if (!string.IsNullOrEmpty(status) && s.Status != status)
            {
                return false;
            }
            if (string.IsNullOrEmpty(search))
            {
                return true;
            }

            var normalizedIdSearch = search.TrimStart('#');
            if (normalizedIdSearch.StartsWith("VS-", StringComparison.OrdinalIgnoreCase))
            {
                normalizedIdSearch = normalizedIdSearch[3..];
            }

            return s.Vessel.VesselName.Contains(search, StringComparison.OrdinalIgnoreCase)
                || (s.Customer?.CustomerName.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
                || (s.CustomerOrderSlip?.CustomerOrderSlipNumber.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
                || (s.CustomerOrderSlip?.COSNumber?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
                || (s.VoyageNumber?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
                || (int.TryParse(normalizedIdSearch, out var parsedId) && s.VesselScheduleId == parsedId)
                || (JsonSerializer.Deserialize<List<int>>(s.AssignedTugboatIds ?? "[]") ?? []).Any(matchingTugIds.Contains);
        }

        private async Task MarkConflictsAsync(VesselScheduleBoardViewModel board, DateTime from, DateTime to, CancellationToken ct)
        {
            if (board.Schedules.Count == 0)
            {
                return;
            }

            var tugboats = board.Tugboats.Count > 0 ? board.Tugboats : await unitOfWork.Tugboat.GetAllAsync(null, ct);
            var names = tugboats.ToDictionary(t => t.TugboatId, t => t.TugboatName);
            // shortcut: pairwise checks in the visible window; index intervals if schedule volume grows.
            foreach (var schedule in board.Schedules)
            {
                var conflicts = await CheckConflictsAsync(schedule, ct, board.Schedules, names);
                foreach (var conflict in conflicts)
                {
                    if (!board.ConflictReasonsBySchedule.TryGetValue(schedule.VesselScheduleId, out var reasons))
                    {
                        board.ConflictReasonsBySchedule[schedule.VesselScheduleId] = reasons = [];
                    }

                    var shortReason = conflict.Type switch
                    {
                        "Tugboat" => $"Tug clash · VS-{conflict.ConflictingScheduleId} ({conflict.ConflictingVessel})",
                        "Terminal" => $"Terminal clash · VS-{conflict.ConflictingScheduleId} ({conflict.ConflictingVessel})",
                        "Vessel" => $"Vessel duplicate · VS-{conflict.ConflictingScheduleId}",
                        _ => conflict.Message
                    };
                    if (!reasons.Contains(shortReason, StringComparer.Ordinal))
                    {
                        reasons.Add(shortReason);
                    }

                    var start = new[] { schedule.PlannedStart, conflict.ConflictStart, from }.Max();
                    var end = new[] { schedule.PlannedEnd, conflict.ConflictEnd, to }.Min();
                    for (var day = start.Date; day < end; day = day.AddDays(1))
                    {
                        if (!board.ConflictsByDay.TryGetValue(day, out var ids))
                        {
                            board.ConflictsByDay[day] = ids = [];
                        }

                        ids.Add(schedule.VesselScheduleId);
                        ids.Add(conflict.ConflictingScheduleId);
                    }
                }
            }
        }

        public async Task<ServiceResult<int>> CreateAsync(VesselSchedule model, string username, CancellationToken ct = default, bool allowConflicts = false)
        {
            try
            {
                model.Status = MsapConstants.VesselScheduleStatus.Tentative;
                model.CustomerOrderSlipId = null;
                model.Revision = 1;
                model.ApprovedRevision = null;
                model.ApprovedByUserId = null;
                model.ApprovedAt = null;

                foreach (var entry in model.ServiceEntries)
                {
                    entry.TariffBasis ??= TariffChargeBasis.PerHour;
                    entry.BafMethod ??= BafCalculationMethod.PerHour;
                    entry.ManualTariffRate = null;
                    entry.ManualBafRate = null;
                    entry.IsManualTariffOverride = false;
                }

                var error = await ValidateAsync(model, allowConflicts, ct);
                if (error != null) return ServiceResult<int>.Failure(error, ServiceResultStatus.ValidationError);

                var plannedDate = DateOnly.FromDateTime(model.PlannedStart);
                if (await unitOfWork.PostedPeriod.IsMonthClosedAsync(plannedDate.Year, plannedDate.Month, ct))
                {
                    return ServiceResult<int>.Failure($"Cannot create schedule: {plannedDate:MMMM yyyy} is closed.", ServiceResultStatus.ValidationError);
                }

                if (model.ServiceEntries.Any(e => e.VesselScheduleServiceEntryId != 0))
                {
                    return ServiceResult<int>.Failure("New expected services must not contain saved row identifiers.", ServiceResultStatus.ValidationError);
                }

                model.CreatedBy = username;
                model.CreatedDate = DateTimeHelper.GetCurrentPhilippineTime();

                await SetTariffOverridesAsync(model, null, ct);

                await unitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    await unitOfWork.VesselSchedule.AddAsync(model, ct);
                    await unitOfWork.SaveAsync(ct);
                    await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username,
                        $"Created vessel schedule #{model.VesselScheduleId} ({model.Status}, {model.PlannedStart:MM/dd HH:mm} – {model.PlannedEnd:MM/dd HH:mm}). Overlap override: {allowConflicts}",
                        "Vessel Schedule", model.VesselScheduleId, $"VS-{model.VesselScheduleId}"), ct);
                    await unitOfWork.SaveAsync(ct);
                }, ct);

                return ServiceResult<int>.Success(model.VesselScheduleId, "Schedule created successfully.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to create vessel schedule");
                return ServiceResult<int>.Failure("Failed to create schedule. Please try again.");
            }
        }

        public async Task<ServiceResult> UpdateAsync(VesselSchedule model, string username, CancellationToken ct = default, bool allowConflicts = false)
        {
            var result = ServiceResult.Failure("Failed to update schedule. Please try again.");
            try
            {
                await unitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    var existing = await unitOfWork.VesselSchedule.GetForUpdateAsync(model.VesselScheduleId, ct);
                    if (existing == null)
                    {
                        result = ServiceResult.Failure("Schedule not found.", ServiceResultStatus.NotFound);
                        return;
                    }
                    if (existing.Status is MsapConstants.VesselScheduleStatus.Completed or MsapConstants.VesselScheduleStatus.Cancelled)
                    {
                        result = ServiceResult.Failure("Cannot edit a completed or cancelled schedule.", ServiceResultStatus.ValidationError);
                        return;
                    }

                    var newDate = DateOnly.FromDateTime(model.PlannedStart);
                    if (await unitOfWork.PostedPeriod.IsMonthClosedAsync(newDate.Year, newDate.Month, ct))
                    {
                        result = ServiceResult.Failure($"Cannot revise a booking into a closed period ({newDate:MMMM yyyy}).", ServiceResultStatus.ValidationError);
                        return;
                    }

                    CustomerOrderSlip? job = null;
                    if (existing.CustomerOrderSlipId.HasValue)
                    {
                        job = await unitOfWork.CustomerOrderSlip.GetForUpdateAsync(existing.CustomerOrderSlipId.Value, ct);
                        if (job == null)
                        {
                            result = ServiceResult.Failure("Linked COS not found.", ServiceResultStatus.NotFound);
                            return;
                        }
                        if (job.Status != MsapConstants.CustomerOrderSlipStatus.Open)
                        {
                            result = ServiceResult.Failure("This booking already has service records or billing, or its COS is no longer open. Schedule revision is only available before Dispatch Tickets or billing exist.", ServiceResultStatus.ValidationError);
                            return;
                        }
                        if (await unitOfWork.PostedPeriod.IsMonthClosedAsync(job.Date.Year, job.Date.Month, ct))
                        {
                            result = ServiceResult.Failure("Cannot revise a booking in a closed period.", ServiceResultStatus.ValidationError);
                            return;
                        }
                    }

                    var existingTickets = existing.CustomerOrderSlipId.HasValue
                        ? (await unitOfWork.DispatchTicket.GetAllAsync(t => t.CustomerOrderSlipId == existing.CustomerOrderSlipId.Value && t.Status != MsapConstants.DispatchTicketStatus.Deleted, ct)).ToList()
                        : [];
                    var entryIds = existing.ServiceEntries.Select(e => e.VesselScheduleServiceEntryId).ToList();
                    var entryTickets = entryIds.Count > 0
                        ? (await unitOfWork.DispatchTicket.GetAllAsync(t => t.VesselScheduleServiceEntryId.HasValue && entryIds.Contains(t.VesselScheduleServiceEntryId.Value) && t.Status != MsapConstants.DispatchTicketStatus.Deleted, ct)).ToList()
                        : [];
                    bool hasTickets = existingTickets.Count > 0 || entryTickets.Count > 0;
                    bool hasBilling = existing.CustomerOrderSlipId.HasValue && await unitOfWork.Billing.GetAsync(b => b.CustomerOrderSlipId == existing.CustomerOrderSlipId.Value, ct) != null;

                    if (hasTickets || hasBilling || existing.ServiceEntries.Any(e => e.CancelledAt.HasValue))
                    {
                        result = ServiceResult.Failure("This booking already has service records or billing, or its COS is no longer open. Schedule revision is only available before Dispatch Tickets or billing exist.", ServiceResultStatus.ValidationError);
                        return;
                    }

                    var savedEntryIds = existing.ServiceEntries.Select(e => e.VesselScheduleServiceEntryId).ToHashSet();
                    var submittedEntryIds = model.ServiceEntries.Where(e => e.VesselScheduleServiceEntryId != 0).Select(e => e.VesselScheduleServiceEntryId).ToList();
                    if (submittedEntryIds.Any(id => !savedEntryIds.Contains(id)) || submittedEntryIds.Distinct().Count() != submittedEntryIds.Count)
                    {
                        result = ServiceResult.Failure("Expected service rows changed. Reload this booking before editing.", ServiceResultStatus.ValidationError);
                        return;
                    }

                    model.Status = MsapConstants.VesselScheduleStatus.Tentative;
                    foreach (var entry in model.ServiceEntries)
                {
                    entry.TariffBasis ??= TariffChargeBasis.PerHour;
                    entry.BafMethod ??= BafCalculationMethod.PerHour;
                    entry.ManualTariffRate = null;
                    entry.ManualBafRate = null;
                    entry.IsManualTariffOverride = false;
                }

                var error = await ValidateAsync(model, allowConflicts, ct);
                    if (error != null)
                    {
                        result = ServiceResult.Failure(error, ServiceResultStatus.ValidationError);
                        return;
                    }

                    await SetTariffOverridesAsync(model, existing, ct);

                    var changes = new List<string>();
                    List<MsapFieldChange> fieldDiffs = [];
                    if (existing.PlannedStart != model.PlannedStart)
                    {
                        var before = existing.PlannedStart.ToString("dd MMM yyyy, HH:mm");
                        var after = model.PlannedStart.ToString("dd MMM yyyy, HH:mm");
                        changes.Add($"Planned start '{existing.PlannedStart:dd MMM yyyy HH:mm}' -> '{model.PlannedStart:dd MMM yyyy HH:mm}'");
                        fieldDiffs.Add(new MsapFieldChange { Field = nameof(VesselSchedule.PlannedStart), Label = "Planned start", Before = before, After = after });
                    }
                    if (existing.PlannedEnd != model.PlannedEnd)
                    {
                        var before = existing.PlannedEnd.ToString("dd MMM yyyy, HH:mm");
                        var after = model.PlannedEnd.ToString("dd MMM yyyy, HH:mm");
                        changes.Add($"Planned end '{existing.PlannedEnd:dd MMM yyyy HH:mm}' -> '{model.PlannedEnd:dd MMM yyyy HH:mm}'");
                        fieldDiffs.Add(new MsapFieldChange { Field = nameof(VesselSchedule.PlannedEnd), Label = "Planned end", Before = before, After = after });
                    }
                    if ((existing.VoyageNumber ?? "") != (model.VoyageNumber ?? ""))
                    {
                        changes.Add($"Voyage '{existing.VoyageNumber ?? "—"}' -> '{model.VoyageNumber ?? "—"}'");
                        fieldDiffs.Add(new MsapFieldChange { Field = nameof(VesselSchedule.VoyageNumber), Label = "Voyage number", Before = existing.VoyageNumber ?? "—", After = model.VoyageNumber ?? "—" });
                    }
                    if (existing.CustomerId != model.CustomerId)
                    {
                        var newCustomer = model.CustomerId.HasValue
                            ? await unitOfWork.Customer.GetAsync(c => c.CustomerId == model.CustomerId.Value, ct)
                            : null;
                        changes.Add($"Customer ID {existing.CustomerId} -> {model.CustomerId}");
                        fieldDiffs.Add(new MsapFieldChange { Field = nameof(VesselSchedule.CustomerId), Label = "Customer", Before = existing.Customer?.CustomerName ?? $"#{existing.CustomerId}", After = newCustomer?.CustomerName ?? $"#{model.CustomerId}" });
                    }
                    if (existing.VesselId != model.VesselId)
                    {
                        var newVessel = await unitOfWork.Vessel.GetAsync(v => v.VesselId == model.VesselId, ct);
                        changes.Add($"Vessel ID {existing.VesselId} -> {model.VesselId}");
                        fieldDiffs.Add(new MsapFieldChange { Field = nameof(VesselSchedule.VesselId), Label = "Vessel", Before = existing.Vessel?.VesselName ?? $"#{existing.VesselId}", After = newVessel?.VesselName ?? $"#{model.VesselId}" });
                    }
                    if (existing.PortId != model.PortId)
                    {
                        var newPort = await unitOfWork.Port.GetAsync(p => p.PortId == model.PortId, ct);
                        changes.Add($"Port ID {existing.PortId} -> {model.PortId}");
                        fieldDiffs.Add(new MsapFieldChange { Field = nameof(VesselSchedule.PortId), Label = "Port", Before = existing.Port?.PortName ?? $"#{existing.PortId}", After = newPort?.PortName ?? $"#{model.PortId}" });
                    }
                    if (existing.TerminalId != model.TerminalId)
                    {
                        var newTerminal = await unitOfWork.Terminal.GetAsync(t => t.TerminalId == model.TerminalId, ct);
                        changes.Add($"Terminal ID {existing.TerminalId} -> {model.TerminalId}");
                        fieldDiffs.Add(new MsapFieldChange { Field = nameof(VesselSchedule.TerminalId), Label = "Terminal", Before = existing.Terminal?.TerminalName ?? $"#{existing.TerminalId}", After = newTerminal?.TerminalName ?? $"#{model.TerminalId}" });
                    }
                    if ((existing.AssignedTugboatIds ?? "[]") != (model.AssignedTugboatIds ?? "[]"))
                    {
                        var oldTugIds = JsonSerializer.Deserialize<List<int>>(existing.AssignedTugboatIds ?? "[]") ?? [];
                        var newTugIds = JsonSerializer.Deserialize<List<int>>(model.AssignedTugboatIds ?? "[]") ?? [];
                        var combinedTugIds = oldTugIds.Concat(newTugIds).Distinct().ToList();
                        var tugNameMap = combinedTugIds.Count > 0
                            ? (await unitOfWork.Tugboat.GetAllAsync(t => combinedTugIds.Contains(t.TugboatId), ct))
                                .ToDictionary(t => t.TugboatId, t => t.TugboatName)
                            : new Dictionary<int, string>();
                        static string FormatTugNames(List<int> ids, Dictionary<int, string> map) =>
                            ids.Count == 0 ? "None" : string.Join(", ", ids.Select(id => map.TryGetValue(id, out var name) ? name : $"Tug #{id}"));

                        changes.Add($"Assigned tugboats {existing.AssignedTugboatIds ?? "[]"} -> {model.AssignedTugboatIds ?? "[]"}");
                        fieldDiffs.Add(new MsapFieldChange
                        {
                            Field = nameof(VesselSchedule.AssignedTugboatIds),
                            Label = "Assigned tugboats",
                            Before = FormatTugNames(oldTugIds, tugNameMap),
                            After = FormatTugNames(newTugIds, tugNameMap)
                        });
                        var addedTugIds = newTugIds.Except(oldTugIds).ToList();
                        if (addedTugIds.Count > 0)
                        {
                            fieldDiffs.Add(new MsapFieldChange
                            {
                                Field = "_AddedTugboatIds",
                                Label = "_AddedTugboatIds",
                                Before = "",
                                After = string.Join(",", addedTugIds)
                            });
                        }
                    }
                    if (existing.SbmaEnabled != model.SbmaEnabled)
                    {
                        changes.Add($"SBMA share {existing.SbmaEnabled} -> {model.SbmaEnabled}");
                        fieldDiffs.Add(new MsapFieldChange { Field = nameof(VesselSchedule.SbmaEnabled), Label = "SBMA share", Before = existing.SbmaEnabled ? "Enabled" : "Disabled", After = model.SbmaEnabled ? "Enabled" : "Disabled" });
                    }
                    if ((existing.Notes ?? "") != (model.Notes ?? ""))
                    {
                        changes.Add("Notes updated");
                        fieldDiffs.Add(new MsapFieldChange { Field = nameof(VesselSchedule.Notes), Label = "Notes", Before = string.IsNullOrWhiteSpace(existing.Notes) ? "—" : existing.Notes, After = string.IsNullOrWhiteSpace(model.Notes) ? "—" : model.Notes });
                    }

                    var incomingEntries = model.ServiceEntries ?? [];
                    var incomingIds = incomingEntries.Where(e => e.VesselScheduleServiceEntryId > 0).Select(e => e.VesselScheduleServiceEntryId).ToHashSet();
                    var toRemove = existing.ServiceEntries.Where(e => !incomingIds.Contains(e.VesselScheduleServiceEntryId)).ToList();
                    var addedCount = incomingEntries.Count(e => e.VesselScheduleServiceEntryId == 0);
                    var modifiedServices = existing.ServiceEntries.Count(e =>
                    {
                        var matching = incomingEntries.FirstOrDefault(m => m.VesselScheduleServiceEntryId == e.VesselScheduleServiceEntryId);
                        return matching != null && (matching.ServiceId != e.ServiceId || matching.TugboatId != e.TugboatId);
                    });

                    if (toRemove.Count > 0 || addedCount > 0 || modifiedServices > 0)
                    {
                        var sParts = new List<string>();
                        if (addedCount > 0) sParts.Add($"{addedCount} added");
                        if (toRemove.Count > 0) sParts.Add($"{toRemove.Count} removed");
                        if (modifiedServices > 0) sParts.Add($"{modifiedServices} modified");
                        var serviceSummary = string.Join(", ", sParts);
                        changes.Add($"Services updated ({serviceSummary})");
                        fieldDiffs.Add(new MsapFieldChange { Field = nameof(VesselSchedule.ServiceEntries), Label = "Tugboats & services", Before = $"{existing.ServiceEntries.Count} entries", After = serviceSummary });
                    }

                    var changeSummary = changes.Count > 0 ? string.Join("; ", changes) : "No field values changed";
                    var previousRevision = existing.Revision;

                    if (existing.CustomerOrderSlipId.HasValue && job != null)
                    {
                        // Revision-aware reapproval: preserve the existing COS/CustomerOrderSlip identity while incrementing revision and requiring reapproval
                        existing.Revision += 1;
                        existing.Status = MsapConstants.VesselScheduleStatus.Tentative;

                        job.CustomerId = model.CustomerId!.Value;
                        job.VesselId = model.VesselId;
                        job.PortId = model.PortId;
                        job.TerminalId = model.TerminalId;
                        job.Date = DateOnly.FromDateTime(model.PlannedStart);
                        job.PlannedStartTime = model.PlannedStart;
                        job.PlannedEndTime = model.PlannedEnd;
                        job.VoyageNumber = model.VoyageNumber;
                        job.Remarks = model.Notes;
                        List<int> tugs = JsonSerializer.Deserialize<List<int>>(model.AssignedTugboatIds ?? "[]") ?? [];
                        job.RequiredTugCount = Math.Max(tugs.Count, 1);
                        job.PreferredTugboatId = tugs.Count > 0 ? tugs[0] : null;
                        job.EditedBy = username;
                        job.EditedDate = DateTimeHelper.GetCurrentPhilippineTime();
                        await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username,
                            $"Re-approval revision: Updated COS #{job.CustomerOrderSlipNumber} for vessel schedule #{existing.VesselScheduleId} (Rev {previousRevision} -> Rev {existing.Revision}, requires re-approval). Changes: {changeSummary}", "COS", job.CustomerOrderSlipId, job.CustomerOrderSlipNumber), ct);
                    }
                    else
                    {
                        existing.Status = MsapConstants.VesselScheduleStatus.Tentative;
                        existing.CustomerOrderSlipId = null;
                    }

                    existing.CustomerId = model.CustomerId;
                    existing.VesselId = model.VesselId;
                    existing.PortId = model.PortId;
                    existing.TerminalId = model.TerminalId;
                    existing.PlannedStart = model.PlannedStart;
                    existing.PlannedEnd = model.PlannedEnd;
                    existing.AssignedTugboatIds = model.AssignedTugboatIds;
                    existing.VoyageNumber = model.VoyageNumber;
                    existing.IsIoc = model.IsIoc;
                    existing.VesselType = model.VesselType;
                    existing.Notes = model.Notes;
                    existing.CosDiscountPercent = model.CosDiscountPercent;
                    existing.SkipCosDiscount = model.SkipCosDiscount;
                    existing.SbmaEnabled = model.SbmaEnabled;
                    existing.EditedBy = username;
                    existing.EditedDate = DateTimeHelper.GetCurrentPhilippineTime();

                    // Sync expected service entries
                    if (toRemove.Count > 0)
                    {
                        foreach (var rem in toRemove)
                        {
                            existing.ServiceEntries.Remove(rem);
                        }
                        unitOfWork.VesselSchedule.RemoveServiceEntries(toRemove);
                    }
                    List<int> modifiedEntryIds = [];
                    foreach (var existingEntry in existing.ServiceEntries)
                    {
                        var matching = incomingEntries.FirstOrDefault(e => e.VesselScheduleServiceEntryId == existingEntry.VesselScheduleServiceEntryId);
                        if (matching != null)
                        {
                            var serviceChanged = existingEntry.ServiceId != matching.ServiceId;
                            if (serviceChanged || existingEntry.TugboatId != matching.TugboatId)
                            {
                                modifiedEntryIds.Add(existingEntry.VesselScheduleServiceEntryId);
                            }
                            existingEntry.TugboatId = matching.TugboatId;
                            existingEntry.ServiceId = matching.ServiceId;
                            if (serviceChanged)
                            {
                                existingEntry.TariffBasis = TariffChargeBasis.PerHour;
                                existingEntry.BafMethod = BafCalculationMethod.PerHour;
                                existingEntry.ManualTariffRate = null;
                                existingEntry.IsManualTariffOverride = false;
                                existingEntry.ManualBafRate = null;
                            }
                            else
                            {
                                existingEntry.TariffBasis ??= TariffChargeBasis.PerHour;
                                existingEntry.BafMethod ??= BafCalculationMethod.PerHour;
                            }
                        }
                    }
                    List<VesselScheduleServiceEntry> addedEntries = [];
                    foreach (var newEntry in incomingEntries.Where(e => e.VesselScheduleServiceEntryId == 0))
                    {
                        var createdEntry = new VesselScheduleServiceEntry
                        {
                            VesselScheduleId = existing.VesselScheduleId,
                            TugboatId = newEntry.TugboatId,
                            ServiceId = newEntry.ServiceId,
                            TariffBasis = TariffChargeBasis.PerHour,
                            BafMethod = BafCalculationMethod.PerHour,
                            ManualTariffRate = null,
                            IsManualTariffOverride = false,
                            ManualBafRate = null
                        };
                        existing.ServiceEntries.Add(createdEntry);
                        addedEntries.Add(createdEntry);
                    }

                    var auditText = existing.CustomerOrderSlipId.HasValue
                        ? $"Re-approval revision: Vessel schedule #{model.VesselScheduleId} (Rev {previousRevision} -> Rev {existing.Revision}, requires re-approval). Changes: {changeSummary}. Overlap override: {allowConflicts}"
                        : $"Updated tentative vessel schedule #{model.VesselScheduleId}. Changes: {changeSummary}. Overlap override: {allowConflicts}";
                    await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username, auditText, "Vessel Schedule", model.VesselScheduleId, $"VS-{model.VesselScheduleId}"), ct);
                    await unitOfWork.SaveAsync(ct);

                    if (existing.CustomerOrderSlipId.HasValue && fieldDiffs.Count > 0)
                    {
                        var changedEntryIds = addedEntries.Select(e => e.VesselScheduleServiceEntryId).Concat(modifiedEntryIds).Distinct().ToList();
                        if (changedEntryIds.Count > 0)
                        {
                            fieldDiffs.Add(new MsapFieldChange
                            {
                                Field = "_AddedServiceEntryIds",
                                Label = "_AddedServiceEntryIds",
                                Before = "",
                                After = string.Join(",", changedEntryIds)
                            });
                        }
                        await unitOfWork.MsapAdjustmentLog.AddAsync(new MsapAdjustmentLog
                        {
                            DocumentType = "VesselSchedule",
                            RecordId = existing.VesselScheduleId,
                            ReferenceNumber = job?.CustomerOrderSlipNumber ?? $"#{existing.VesselScheduleId}",
                            Reason = $"Schedule revised (Rev {previousRevision} -> Rev {existing.Revision})",
                            ChangesJson = JsonSerializer.Serialize(fieldDiffs),
                            EditedBy = username,
                            EditedDate = DateTimeHelper.GetCurrentPhilippineTime()
                        }, ct);
                        await unitOfWork.SaveAsync(ct);
                    }
                    result = ServiceResult.Success(existing.CustomerOrderSlipId.HasValue
                        ? $"Schedule updated (Revision {existing.Revision}). Reapproval is required before ticket entry."
                        : "Schedule updated. Review and confirm the booking before creating its COS.");
                }, ct);

                return result;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to update vessel schedule {Id}", model.VesselScheduleId);
                return result.IsSuccess ? ServiceResult.Failure("Failed to update schedule. Please try again.") : result;
            }
        }

        public async Task<ServiceResult<int>> StartUrgentEntryAsync(int id, string username, CancellationToken ct = default)
        {
            var result = ServiceResult<int>.Failure("Unable to open urgent ticket entry.");
            try
            {
                await unitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    var schedule = await unitOfWork.VesselSchedule.GetForUpdateAsync(id, ct);
                    if (schedule == null || schedule.Status is MsapConstants.VesselScheduleStatus.Completed or MsapConstants.VesselScheduleStatus.Cancelled)
                    {
                        return;
                    }
                    if (schedule.CustomerOrderSlipId.HasValue)
                    {
                        result = ServiceResult<int>.Success(schedule.CustomerOrderSlipId.Value);
                        return;
                    }
                    schedule = await unitOfWork.VesselSchedule.GetScheduleWithDetailsAsync(id, ct);
                    if (schedule == null || schedule.ServiceEntries.Count == 0
                        || string.IsNullOrEmpty(schedule.AssignedTugboatIds) || schedule.AssignedTugboatIds == "[]")
                    {
                        result = ServiceResult<int>.Failure("Complete the booking and assign tugboat services before recording an urgent ticket.");
                        return;
                    }
                    // Factual entry does not authorize dispatch or acknowledge planned overlaps.
                    var error = await ValidateAsync(schedule, true, ct);
                    if (error != null)
                    {
                        result = ServiceResult<int>.Failure(error);
                        return;
                    }
                    var created = await customerOrderSlipService.CreateCustomerOrderSlipAsync(BuildCustomerOrderSlip(schedule), username, ct);
                    if (!created.IsSuccess)
                    {
                        throw new InvalidOperationException(created.Message);
                    }
                    schedule.CustomerOrderSlipId = created.Data;
                    await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username,
                        $"Opened urgent ticket entry for booking #{id}; approval remains pending and billing is blocked.", "Vessel Schedule", id, $"VS-{id}"), ct);
                    await unitOfWork.SaveAsync(ct);
                    result = ServiceResult<int>.Success(created.Data, "Record the actual service. Schedule approval is still required before billing.");
                }, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to open urgent ticket entry for schedule {Id}", id);
                return ServiceResult<int>.Failure("Unable to open urgent ticket entry. Refresh the schedule and try again.");
            }
            return result;
        }

        public async Task<ServiceResult<int>> ConfirmAsync(int id, DateTime reviewedAt, string username, CancellationToken ct = default, bool allowConflicts = false, string? userId = null)
        {
            var result = ServiceResult<int>.Failure("Failed to confirm schedule. Please try again.");
            try
            {
                await unitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    var schedule = await unitOfWork.VesselSchedule.GetForUpdateAsync(id, ct);
                    if (schedule == null)
                    {
                        result = ServiceResult<int>.Failure("Schedule not found.", ServiceResultStatus.NotFound);
                        return;
                    }
                    if (schedule.Status is MsapConstants.VesselScheduleStatus.Completed or MsapConstants.VesselScheduleStatus.Cancelled)
                    {
                        result = ServiceResult<int>.Failure("Completed or cancelled schedules cannot be confirmed.", ServiceResultStatus.ValidationError);
                        return;
                    }

                    // Idempotent repeated confirmation check
                    if (schedule.CustomerOrderSlipId.HasValue && schedule.ApprovedRevision == schedule.Revision)
                    {
                        result = ServiceResult<int>.Success(schedule.CustomerOrderSlipId.Value, "This schedule is already confirmed.");
                        return;
                    }

                    if (reviewedAt != (schedule.EditedDate ?? schedule.CreatedDate))
                    {
                        result = ServiceResult<int>.Failure("The booking changed. Review its current details before confirming.", ServiceResultStatus.ValidationError);
                        return;
                    }

                    var approverUserId = userId ?? (await unitOfWork.UserAccess.GetAsync(u => u.UserName == username, ct))?.UserId ?? username;

                    var error = await ValidateAsync(schedule, allowConflicts, ct, confirming: true);
                    if (error != null)
                    {
                        result = ServiceResult<int>.Failure(error, ServiceResultStatus.ValidationError);
                        return;
                    }

                    if (!schedule.CustomerOrderSlipId.HasValue)
                    {
                        var created = await customerOrderSlipService.CreateCustomerOrderSlipAsync(BuildCustomerOrderSlip(schedule), username, ct);
                        if (!created.IsSuccess)
                        {
                            result = ServiceResult<int>.Failure(created.Message ?? "COS creation failed.", created.Status);
                            throw new InvalidOperationException(result.Message);
                        }
                        schedule.CustomerOrderSlipId = created.Data;
                    }
                    else
                    {
                        // Preserve existing CustomerOrderSlip identity and sync details
                        var job = await unitOfWork.CustomerOrderSlip.GetForUpdateAsync(schedule.CustomerOrderSlipId.Value, ct);
                        var existingTickets = (await unitOfWork.DispatchTicket.GetAllAsync(
                            t => t.CustomerOrderSlipId == schedule.CustomerOrderSlipId
                                && t.Status != MsapConstants.DispatchTicketStatus.Deleted, ct)).ToList();
                        if (job?.Status != MsapConstants.CustomerOrderSlipStatus.Open
                            || existingTickets.Any(t => t.BillingId.HasValue
                                || t.Status != MsapConstants.DispatchTicketStatus.AwaitingRate
                                || !schedule.ServiceEntries.Any(e => e.VesselScheduleServiceEntryId == t.VesselScheduleServiceEntryId
                                    && e.TugboatId == t.TugBoatId && e.ServiceId == t.ServiceId))
                            || await unitOfWork.Billing.GetAsync(b => b.CustomerOrderSlipId == schedule.CustomerOrderSlipId, ct) != null)
                        {
                            result = ServiceResult<int>.Failure("Only unbilled urgent tickets awaiting calculation can be retained during approval. Review the COS and ticket states.", ServiceResultStatus.ValidationError);
                            return;
                        }
                        if (await unitOfWork.PostedPeriod.IsMonthClosedAsync(job.Date.Year, job.Date.Month, ct))
                        {
                            result = ServiceResult<int>.Failure("Cannot reapprove a booking in a closed period.", ServiceResultStatus.ValidationError);
                            return;
                        }
                        var updatedJob = BuildCustomerOrderSlip(schedule);
                        job.CustomerId = updatedJob.CustomerId;
                        job.VesselId = updatedJob.VesselId;
                        job.PortId = updatedJob.PortId;
                        job.TerminalId = updatedJob.TerminalId;
                        job.Date = updatedJob.Date;
                        job.PlannedStartTime = updatedJob.PlannedStartTime;
                        job.PlannedEndTime = updatedJob.PlannedEndTime;
                        job.VoyageNumber = updatedJob.VoyageNumber;
                        job.Remarks = updatedJob.Remarks;
                        job.RequiredTugCount = updatedJob.RequiredTugCount;
                        job.PreferredTugboatId = updatedJob.PreferredTugboatId;
                        job.EditedBy = username;
                        job.EditedDate = DateTimeHelper.GetCurrentPhilippineTime();
                    }

                    // Revision-aware approval evidence
                    schedule.ApprovedRevision = schedule.Revision;
                    schedule.ApprovedByUserId = approverUserId;
                    schedule.ApprovedAt = DateTimeHelper.GetCurrentPhilippineTime();

                    if (schedule.Status != MsapConstants.VesselScheduleStatus.InProgress)
                    {
                        schedule.Status = MsapConstants.VesselScheduleStatus.Confirmed;
                    }
                    List<DispatchTicket> tickets = (await unitOfWork.DispatchTicket.GetAllAsync(t => t.CustomerOrderSlipId == schedule.CustomerOrderSlipId, ct)).ToList();
                    foreach (var ticket in tickets.Where(t => t.Status != MsapConstants.DispatchTicketStatus.Deleted))
                    {
                        if (ticket.Status == MsapConstants.DispatchTicketStatus.Billed
                            || await unitOfWork.PostedPeriod.IsMonthClosedAsync(ticket.Date.Year, ticket.Date.Month, ct)
                            || (ticket.DateLeft.HasValue && await unitOfWork.PostedPeriod.IsMonthClosedAsync(ticket.DateLeft.Value.Year, ticket.DateLeft.Value.Month, ct))
                            || (ticket.DateArrived.HasValue && await unitOfWork.PostedPeriod.IsMonthClosedAsync(ticket.DateArrived.Value.Year, ticket.DateArrived.Value.Month, ct)))
                        {
                            throw new InvalidOperationException("A ticket is billed or belongs to a closed period. Approval cannot change its charges.");
                        }
                        var blocker = await ScheduledTicketCharges.ApplyAsync(unitOfWork, ticket, schedule, username, ct);
                        await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username,
                            $"Applied approved COS terms to urgent ticket #{ticket.DispatchNumber}: {blocker ?? "Charges calculated"}",
                            "Dispatch Ticket", ticket.DispatchTicketId, ticket.DispatchNumber), ct);
                    }
                    SbmaShareCalculator.Apply(tickets, schedule.SbmaEnabled);
                    schedule.EditedBy = username;
                    schedule.EditedDate = DateTimeHelper.GetCurrentPhilippineTime();

                    await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username,
                        $"Confirmed vessel schedule #{id} revision #{schedule.Revision}; linked COS #{schedule.CustomerOrderSlipId}. Overlap override: {allowConflicts}", "Vessel Schedule", id, $"VS-{id}"), ct);
                    await unitOfWork.SaveAsync(ct);
                    result = ServiceResult<int>.Success(schedule.CustomerOrderSlipId.Value, "Schedule approved. The linked COS and any recorded tickets were retained.");
                }, ct);
                return result;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to confirm vessel schedule {Id}", id);
                return result.IsSuccess ? ServiceResult<int>.Failure("Failed to confirm schedule. Please try again.") : result;
            }
        }

        public Task<ServiceResult> ChangeStatusAsync(int id, string status, string username, CancellationToken ct = default)
        {
            return ChangeStatusAsync(id, status, username, null, ct);
        }

        public async Task<ServiceResult> ChangeStatusAsync(int id, string status, string username, string? reason, CancellationToken ct = default)
        {
            if (status is not (MsapConstants.VesselScheduleStatus.Cancelled or MsapConstants.VesselScheduleStatus.Completed))
            {
                return ServiceResult.Failure("Choose Cancel Schedule or Complete Schedule.", ServiceResultStatus.ValidationError);
            }
            var result = ServiceResult.Failure("Failed to change schedule status. Please try again.");
            try
            {
                await unitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    var schedule = await unitOfWork.VesselSchedule.GetForUpdateAsync(id, ct);
                    if (schedule == null)
                    {
                        result = ServiceResult.Failure("Schedule not found.", ServiceResultStatus.NotFound);
                        return;
                    }
                    if (schedule.Status is MsapConstants.VesselScheduleStatus.Completed or MsapConstants.VesselScheduleStatus.Cancelled
                        || (status == MsapConstants.VesselScheduleStatus.Completed && schedule.CustomerOrderSlipId == null))
                    {
                        result = ServiceResult.Failure("This schedule cannot make that transition.", ServiceResultStatus.ValidationError);
                        return;
                    }
                    if (status == MsapConstants.VesselScheduleStatus.Cancelled)
                    {
                        var entryIds = schedule.ServiceEntries.Select(e => e.VesselScheduleServiceEntryId).ToList();
                        if (entryIds.Count > 0 && await unitOfWork.DispatchTicket.GetAsync(t => t.VesselScheduleServiceEntryId.HasValue && entryIds.Contains(t.VesselScheduleServiceEntryId.Value) && t.Status != MsapConstants.DispatchTicketStatus.Deleted, ct) != null)
                        {
                            result = ServiceResult.Failure("Cannot cancel schedule with active Dispatch Tickets. Resolve or void active tickets first.", ServiceResultStatus.ValidationError);
                            return;
                        }
                    }
                    if (schedule.CustomerOrderSlipId.HasValue)
                    {
                        result = status == MsapConstants.VesselScheduleStatus.Cancelled
                            ? await customerOrderSlipService.CancelCustomerOrderSlipAsync(schedule.CustomerOrderSlipId.Value, username, reason, ct)
                            : await customerOrderSlipService.CompleteBookingAsync(schedule.CustomerOrderSlipId.Value, username, ct);
                        if (!result.IsSuccess)
                        {
                            throw new InvalidOperationException(result.Message);
                        }
                        return;
                    }
                    schedule.Status = status;
                    schedule.EditedBy = username;
                    schedule.EditedDate = DateTimeHelper.GetCurrentPhilippineTime();
                    var reasonSuffix = string.IsNullOrWhiteSpace(reason) ? "" : $". Reason: {reason.Trim()}";
                    var cancelAudit = status == MsapConstants.VesselScheduleStatus.Cancelled
                        ? $"User-initiated cancellation: Vessel schedule #{id} cancelled by {username}{reasonSuffix}; booking records retained."
                        : $"Vessel schedule #{id} marked {status}; booking records retained.";
                    await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username, cancelAudit, "Vessel Schedule", id, $"VS-{id}"), ct);
                    await unitOfWork.SaveAsync(ct);
                    result = ServiceResult.Success($"Schedule marked {status.ToLowerInvariant()}. Linked operational records were retained.");
                }, ct);
                return result;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to change vessel schedule {Id}", id);
                return result.IsSuccess ? ServiceResult.Failure("Failed to change schedule status. Please try again.") : result;
            }
        }

        private static CustomerOrderSlip BuildCustomerOrderSlip(VesselSchedule schedule)
        {
            var tugs = JsonSerializer.Deserialize<List<int>>(schedule.AssignedTugboatIds ?? "[]") ?? [];
            return new CustomerOrderSlip
            {
                Date = DateOnly.FromDateTime(schedule.PlannedStart),
                CustomerId = schedule.CustomerId!.Value,
                VesselId = schedule.VesselId,
                PortId = schedule.PortId,
                TerminalId = schedule.TerminalId,
                VoyageNumber = schedule.VoyageNumber,
                PlannedStartTime = schedule.PlannedStart,
                PlannedEndTime = schedule.PlannedEnd,
                PreferredTugboatId = tugs.Count > 0 ? tugs[0] : null,
                RequiredTugCount = Math.Max(tugs.Count, 1),
                Remarks = schedule.Notes
            };
        }

        public async Task<ServiceResult> DeleteAsync(int id, string username, CancellationToken ct = default)
        {
            try
            {
                var result = ServiceResult.Failure("Schedule not found.", ServiceResultStatus.NotFound);
                await unitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    var existing = await unitOfWork.VesselSchedule.GetForUpdateAsync(id, ct);
                    if (existing == null)
                    {
                        return;
                    }
                    if (existing.Status != MsapConstants.VesselScheduleStatus.Tentative || existing.CustomerOrderSlipId != null)
                    {
                        result = ServiceResult.Failure("Only tentative schedules without a COS can be deleted. Cancel an active schedule to retain its history.", ServiceResultStatus.ValidationError);
                        return;
                    }
                    if (existing.ServiceEntries.Count > 0)
                    {
                        unitOfWork.VesselSchedule.RemoveServiceEntries(existing.ServiceEntries.ToList());
                        existing.ServiceEntries.Clear();
                    }
                    await unitOfWork.VesselSchedule.RemoveAsync(existing, ct);
                    await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username, $"Deleted vessel schedule #{id}", "Vessel Schedule", id, $"VS-{id}"), ct);
                    await unitOfWork.SaveAsync(ct);
                    result = ServiceResult.Success("Schedule deleted successfully.");
                }, ct);
                return result;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to delete vessel schedule {Id}", id);
                return ServiceResult.Failure("Failed to delete schedule. Please try again.");
            }
        }

        public async Task<VesselSchedule?> GetByIdAsync(int id, CancellationToken ct = default)
        {
            return await unitOfWork.VesselSchedule.GetScheduleWithDetailsAsync(id, ct);
        }

        public async Task<IEnumerable<VesselSchedule>> GetSchedulesAsync(DateTime? from, DateTime? to, CancellationToken ct = default)
        {
            return await unitOfWork.VesselSchedule.GetSchedulesWithDetailsAsync(from, to, ct);
        }

        private async Task<string?> ValidateAsync(VesselSchedule model, bool allowConflicts, CancellationToken ct, bool confirming = false)
        {
            if (string.IsNullOrWhiteSpace(model.VoyageNumber))
            {
                return "Please enter a voyage number.";
            }
            if (model.VoyageNumber.Length > 50)
            {
                return "Voyage number must be at most 50 characters.";
            }
            var customer = model.CustomerId is > 0
                ? await unitOfWork.Customer.GetAsync(c => c.CustomerId == model.CustomerId, ct) : null;
            if (model.CustomerId is not > 0 || customer == null)
            {
                return "Choose a valid customer before saving or confirming the schedule.";
            }
            if (model.PlannedStart.Year < 1900 || model.PlannedEnd.Year > 9998 || model.PlannedEnd <= model.PlannedStart)
                return "Use dates between 1900 and 9998, with planned end after planned start.";
            if (model.Status is not (MsapConstants.VesselScheduleStatus.Tentative or MsapConstants.VesselScheduleStatus.Confirmed
                or MsapConstants.VesselScheduleStatus.InProgress or MsapConstants.VesselScheduleStatus.Completed or MsapConstants.VesselScheduleStatus.Cancelled))
                return "Choose a valid schedule status.";
            var vessel = await unitOfWork.Vessel.GetAsync(v => v.VesselId == model.VesselId, ct);
            if (vessel == null) return "Choose a valid vessel.";
            var terminal = await unitOfWork.Terminal.GetAsync(t => t.TerminalId == model.TerminalId && t.PortId == model.PortId, ct);
            if (terminal == null) return "Choose a terminal belonging to the selected port.";
            if (!confirming)
            {
                var port = await unitOfWork.Port.GetAsync(p => p.PortId == model.PortId, ct);
                model.CosDiscountPercent = customer.DefaultCosDiscountPercent;
                model.SkipCosDiscount = false;
                model.IsIoc = terminal.IsIoc;
                var portName = port?.PortName.Trim() ?? "";
                model.SbmaEnabled = portName.Equals("Subic", StringComparison.OrdinalIgnoreCase)
                    || portName.StartsWith("Subic ", StringComparison.OrdinalIgnoreCase);
            }
            model.IsIoc ??= terminal.IsIoc;
            model.VesselType = vessel.VesselType == "FOREIGN" ? "Foreign" : "Local";

            if (model.CosDiscountPercent.HasValue && (model.CosDiscountPercent.Value < 0 || model.CosDiscountPercent.Value > 100))
            {
                return "COS discount percentage must be between 0% and 100%.";
            }

            List<int> tugIds;
            try
            {
                tugIds = string.IsNullOrEmpty(model.AssignedTugboatIds)
                    ? [] : JsonSerializer.Deserialize<List<int>>(model.AssignedTugboatIds) ?? [];
            }
            catch (JsonException) { return "Invalid tugboat assignment."; }
            tugIds = tugIds.Distinct().ToList();
            var tugs = await unitOfWork.Tugboat.GetAllAsync(t => tugIds.Contains(t.TugboatId), ct);
            if (tugs.Count() != tugIds.Count) return "Choose valid tugboats.";
            model.AssignedTugboatIds = tugIds.Count == 0 ? null : JsonSerializer.Serialize(tugIds);

            if (model.ServiceEntries != null)
            {
                var serviceIds = model.ServiceEntries.Select(e => e.ServiceId).Distinct().ToList();
                var validServices = (await unitOfWork.Service.GetAllAsync(service => serviceIds.Contains(service.ServiceId), ct))
                    .ToDictionary(service => service.ServiceId);
                foreach (var entry in model.ServiceEntries)
                {
                    if (!tugIds.Contains(entry.TugboatId))
                    {
                        return "Each expected service must belong to an assigned tugboat.";
                    }
                    if (entry.TariffBasis.HasValue && !Enum.IsDefined(entry.TariffBasis.Value)
                        || entry.BafMethod.HasValue && !Enum.IsDefined(entry.BafMethod.Value))
                    {
                        return "Choose a valid tariff basis and BAF method.";
                    }
                    if (!validServices.TryGetValue(entry.ServiceId, out var service))
                    {
                        return "Choose a valid service for each service entry.";
                    }
                    if (entry.ManualTariffRate.HasValue && (entry.ManualTariffRate.Value < 0 || entry.ManualTariffRate.Value > 99999999999999.9999m))
                    {
                        return "Manual tariff rate must be between 0 and 99,999,999,999,999.9999.";
                    }
                    if (entry.ManualBafRate.HasValue && (entry.ManualBafRate.Value < 0 || entry.ManualBafRate.Value > 99999999999999.9999m))
                    {
                        return "Manual BAF rate must be between 0 and 99,999,999,999,999.9999.";
                    }
                    if (entry.CancelledAt.HasValue)
                    {
                        continue;
                    }
                    if (MsapConstants.IsWateringService(service.ServiceNumber))
                    {
                        continue;
                    }
                    if (entry.ManualTariffRate.HasValue && entry.ManualTariffRate.Value == 0)
                    {
                        entry.ManualTariffRate = null;
                    }
                    var rateDate = DateOnly.FromDateTime(model.PlannedStart);
                    var tariffRate = entry.ManualTariffRate
                        ?? (await unitOfWork.TariffTable.GetApplicableRateAsync(model.CustomerId.Value, model.TerminalId, entry.ServiceId, rateDate, ct, vessel.VesselType))?.Dispatch;
                    if (confirming && tariffRate is not > 0)
                    {
                        var serviceName = string.IsNullOrWhiteSpace(service.ServiceName) ? $"Service #{entry.ServiceId}" : service.ServiceName;
                        return $"Cannot approve schedule with pending rate on {serviceName}. Establish rate in Rate Editor or set an authorized manual rate.";
                    }
                }
            }

            if (model.Status == MsapConstants.VesselScheduleStatus.Cancelled) return null;
            if ((confirming || model.Status is MsapConstants.VesselScheduleStatus.Confirmed or MsapConstants.VesselScheduleStatus.InProgress)
                && tugIds.Count == 0)
            {
                return "Assign at least one tugboat before confirming the schedule. Use Tentative while planning.";
            }
            var conflicts = await CheckConflictsAsync(model, ct);
            if (conflicts.Count > 0 && !allowConflicts)
            {
                return "Overlapping plans:\n" + string.Join("\n\n", conflicts.Select(c => c.Message));
            }
            return null;
        }

        private async Task SetTariffOverridesAsync(VesselSchedule model, VesselSchedule? previous, CancellationToken ct)
        {
            var vesselType = model.Vessel?.VesselType ?? model.VesselType;
            if (string.IsNullOrWhiteSpace(vesselType) && model.VesselId > 0)
            {
                vesselType = (await unitOfWork.Vessel.GetAsync(v => v.VesselId == model.VesselId, ct))?.VesselType;
            }
            foreach (VesselScheduleServiceEntry entry in model.ServiceEntries)
            {
                VesselScheduleServiceEntry? saved = previous?.ServiceEntries.SingleOrDefault(item => item.VesselScheduleServiceEntryId == entry.VesselScheduleServiceEntryId);
                if (saved != null && previous!.CustomerId == model.CustomerId && previous.PortId == model.PortId
                    && previous.TerminalId == model.TerminalId && saved.ServiceId == entry.ServiceId
                    && saved.ManualTariffRate == entry.ManualTariffRate)
                {
                    entry.IsManualTariffOverride = saved.IsManualTariffOverride;
                    continue;
                }
                TariffRate? rate = entry.ManualTariffRate.HasValue
                    ? await unitOfWork.TariffTable.GetApplicableRateAsync(model.CustomerId!.Value, model.TerminalId,
                        entry.ServiceId, DateOnly.FromDateTime(model.PlannedStart), ct, vesselType) : null;
                entry.IsManualTariffOverride = entry.ManualTariffRate.HasValue && rate != null && rate.Dispatch != entry.ManualTariffRate;
            }
        }

        public async Task<List<ScheduleConflict>> CheckConflictsAsync(VesselSchedule schedule, CancellationToken ct = default,
            IEnumerable<VesselSchedule>? candidates = null, IReadOnlyDictionary<int, string>? tugboatNames = null)
        {
            var conflicts = new List<ScheduleConflict>();
            if (schedule.Status == MsapConstants.VesselScheduleStatus.Cancelled) return conflicts;
            var from = schedule.PlannedStart;
            var to = schedule.PlannedEnd;
            var allSchedules = candidates ?? await GetSchedulesAsync(from, to, ct);
            var others = allSchedules.Where(s => s.VesselScheduleId != schedule.VesselScheduleId
                && s.Status != MsapConstants.VesselScheduleStatus.Cancelled
                && s.PlannedStart < schedule.PlannedEnd && s.PlannedEnd > schedule.PlannedStart).ToList();
            foreach (var s in others.Where(s => s.VesselId == schedule.VesselId))
            {
                conflicts.Add(new ScheduleConflict
                {
                    Type = "Vessel",
                    Message = $"Vessel '{s.Vessel.VesselName}' already has schedule #{s.VesselScheduleId} ({s.PlannedStart:MMM d HH:mm} – {s.PlannedEnd:MMM d HH:mm}).",
                    ConflictingScheduleId = s.VesselScheduleId,
                    ConflictingVessel = s.Vessel.VesselName,
                    ConflictStart = s.PlannedStart,
                    ConflictEnd = s.PlannedEnd
                });
            }

            // Terminal overlap
            foreach (var s in others.Where(s =>
                s.TerminalId == schedule.TerminalId &&
                s.PlannedStart < schedule.PlannedEnd &&
                s.PlannedEnd > schedule.PlannedStart))
            {
                conflicts.Add(new ScheduleConflict
                {
                    Type = "Terminal",
                    Message = $"Terminal '{s.Terminal.TerminalName}' has an overlapping plan for '{s.Vessel.VesselName}'.",
                    ConflictingScheduleId = s.VesselScheduleId,
                    ConflictingVessel = s.Vessel.VesselName,
                    ConflictStart = s.PlannedStart,
                    ConflictEnd = s.PlannedEnd
                });
            }

            // Tugboat overlap
            var tugboatIds = string.IsNullOrEmpty(schedule.AssignedTugboatIds)
                ? new List<int>()
                : JsonSerializer.Deserialize<List<int>>(schedule.AssignedTugboatIds) ?? new();

            if (tugboatIds.Count > 0)
            {
                tugboatNames ??= (await unitOfWork.Tugboat.GetAllAsync(t => tugboatIds.Contains(t.TugboatId), ct))
                    .ToDictionary(t => t.TugboatId, t => t.TugboatName);

                foreach (var s in others)
                {
                    var otherTugIds = string.IsNullOrEmpty(s.AssignedTugboatIds)
                        ? new List<int>()
                        : JsonSerializer.Deserialize<List<int>>(s.AssignedTugboatIds) ?? new();
                    if (otherTugIds.Count == 0)
                    {
                        continue;
                    }

                    var shared = tugboatIds.Intersect(otherTugIds).ToList();
                    if (shared.Count > 0 &&
                        s.PlannedStart < schedule.PlannedEnd &&
                        s.PlannedEnd > schedule.PlannedStart)
                    {
                        conflicts.Add(new ScheduleConflict
                        {
                            Type = "Tugboat",
                            Message = $"Tugboat(s) '{string.Join(", ", shared.Select(id => tugboatNames.GetValueOrDefault(id, $"#{id}")))}' assigned to '{s.Vessel.VesselName}'.",
                            ConflictingScheduleId = s.VesselScheduleId,
                            ConflictingVessel = s.Vessel.VesselName,
                            ConflictStart = s.PlannedStart,
                            ConflictEnd = s.PlannedEnd
                        });
                    }
                }
            }

            return conflicts;
        }
    }
}
