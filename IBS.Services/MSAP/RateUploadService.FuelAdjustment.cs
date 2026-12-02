using System.Text.Json;
using IBS.DataAccess.MSAP.Data;
using IBS.Models;
using IBS.Models.MSAP;
using IBS.Models.MSAP.Enums;
using IBS.Models.MSAP.ViewModels;
using IBS.Utility.MSAP.Constants;
using IBS.Utility.MSAP.Helpers;
using Microsoft.EntityFrameworkCore;

namespace IBS.Services.MSAP
{
    public partial class RateUploadService
    {
        public Task<FuelBannerViewModel> GetFuelBannerAsync(CancellationToken ct, bool includeHistory = false)
        {
            return GetFuelBannerAsync(_db, ct, includeHistory);
        }

        public static async Task<FuelBannerViewModel> GetFuelBannerAsync(MsapDbContext db, CancellationToken ct, bool includeHistory = false)
        {
            var today = DateOnly.FromDateTime(DateTimeHelper.GetCurrentPhilippineTime());
            var dueTuesday = ScheduledTicketCharges.BafCycleStart(today);

            var approvedEntries = await db.MsapFuelPriceAdjustments.AsNoTracking()
                .Where(x => x.Company == MsapConstants.Company_MMSI && x.ApprovedAt != null)
                .OrderByDescending(x => x.EffectiveDate)
                .ThenByDescending(x => x.ApprovedAt)
                .ToListAsync(ct);

            var lastApproved = approvedEntries.FirstOrDefault();
            var hasApprovedForWeek = approvedEntries.Any(x => x.EffectiveDate >= dueTuesday);
            var currentCumulative = approvedEntries.Sum(x => x.PriceChangePerLiter);

            var activeDraft = await db.MsapFuelPriceAdjustments.AsNoTracking()
                .Where(x => x.Company == MsapConstants.Company_MMSI && x.ApprovedAt == null)
                .OrderByDescending(x => x.UpdatedAt ?? x.CreatedAt)
                .FirstOrDefaultAsync(ct);

            var optedInCount = await CountOptedInFuelRatesAsync(db, dueTuesday, ct);

            var recent = includeHistory
                ? await db.MsapFuelPriceAdjustments.AsNoTracking()
                    .Where(x => x.Company == MsapConstants.Company_MMSI)
                    .OrderByDescending(x => x.EffectiveDate)
                    .ThenByDescending(x => x.CreatedAt)
                    .Take(12)
                    .ToListAsync(ct)
                : [];

            return new FuelBannerViewModel
            {
                ShowTuesdayBanner = !hasApprovedForWeek,
                DueTuesdayDate = dueTuesday,
                LastApprovedDate = lastApproved?.EffectiveDate,
                LastApprovedDelta = lastApproved?.PriceChangePerLiter,
                CurrentCumulativePerLiter = currentCumulative,
                ActiveDraftId = activeDraft?.FuelPriceAdjustmentId,
                ActiveDraftDate = activeDraft?.EffectiveDate,
                ActiveDraftDelta = activeDraft?.PriceChangePerLiter,
                OptedInRateCount = optedInCount,
                RecentAdjustments = recent
            };
        }

        public async Task<ServiceResult<Guid>> CreateFuelDraftAsync(FuelPriceCreateDraftRequest request, string userId, CancellationToken ct)
        {
            var validationError = ValidateFuelHeader(request.EffectiveDate, request.PriceChangePerLiter, request.Remarks);
            if (validationError != null)
            {
                return ServiceResult<Guid>.Failure(validationError);
            }

            var actor = await _db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId && u.IsActive, ct);
            if (actor == null || string.IsNullOrWhiteSpace(actor.Name) || actor.Name.Trim().Length > 255)
            {
                return ServiceResult<Guid>.Failure("The account needs a full name of up to 255 characters before recording rate changes.");
            }

            var rows = await BuildFuelCandidateRowsAsync(request.EffectiveDate, request.PriceChangePerLiter, null, ct);
            var priorCumulative = await _db.MsapFuelPriceAdjustments.AsNoTracking()
                .Where(x => x.Company == MsapConstants.Company_MMSI && x.ApprovedAt != null)
                .SumAsync(x => (decimal?)x.PriceChangePerLiter, ct) ?? 0m;

            var now = DateTimeHelper.GetCurrentPhilippineTime();
            var existingDraft = await _db.MsapFuelPriceAdjustments
                .Where(x => x.Company == MsapConstants.Company_MMSI
                    && x.ApprovedAt == null
                    && x.EffectiveDate == request.EffectiveDate)
                .OrderByDescending(x => x.CreatedAt)
                .FirstOrDefaultAsync(ct);

            var draft = existingDraft ?? new FuelPriceAdjustment
            {
                Company = MsapConstants.Company_MMSI,
                CreatedByUserId = userId,
                CreatedBy = actor.Name.Trim(),
                CreatedAt = now
            };

            draft.EffectiveDate = request.EffectiveDate;
            draft.PriceChangePerLiter = decimal.Round(request.PriceChangePerLiter, 2, MidpointRounding.AwayFromZero);
            draft.CumulativePerLiter = decimal.Round(priorCumulative + draft.PriceChangePerLiter, 2, MidpointRounding.AwayFromZero);
            draft.Remarks = string.IsNullOrWhiteSpace(request.Remarks) ? null : request.Remarks.Trim();
            draft.AffectedRowCount = rows.Count;
            draft.RowsJson = JsonSerializer.Serialize(rows);
            draft.UpdatedBy = actor.Name.Trim();
            draft.UpdatedAt = now;

            if (existingDraft == null)
            {
                _db.MsapFuelPriceAdjustments.Add(draft);
            }

            await _db.SaveChangesAsync(ct);
            return ServiceResult<Guid>.Success(draft.FuelPriceAdjustmentId, "Weekly fuel draft prepared for review.");
        }

        public async Task<FuelPriceAdjustmentViewModel?> GetFuelAdjustmentAsync(
            Guid id,
            bool revisionMode,
            bool canEdit,
            bool canApprove,
            bool canReviewTickets,
            CancellationToken ct)
        {
            var adjustment = await _db.MsapFuelPriceAdjustments.AsNoTracking()
                .SingleOrDefaultAsync(x => x.FuelPriceAdjustmentId == id && x.Company == MsapConstants.Company_MMSI, ct);
            if (adjustment == null)
            {
                return null;
            }

            var rows = JsonSerializer.Deserialize<List<FuelPriceAdjustmentRowViewModel>>(adjustment.RowsJson) ?? [];
            var priorCumulative = await _db.MsapFuelPriceAdjustments.AsNoTracking()
                .Where(x => x.Company == MsapConstants.Company_MMSI
                    && x.ApprovedAt != null
                    && x.FuelPriceAdjustmentId != adjustment.FuelPriceAdjustmentId)
                .SumAsync(x => (decimal?)x.PriceChangePerLiter, ct) ?? 0m;

            var model = new FuelPriceAdjustmentViewModel
            {
                Adjustment = adjustment,
                Rows = rows,
                PriorCumulativePerLiter = priorCumulative,
                IsRevisionMode = revisionMode && adjustment.ApprovedAt.HasValue && canApprove,
                CanEdit = canEdit && (!adjustment.ApprovedAt.HasValue || (revisionMode && canApprove)),
                CanApprove = canApprove && (!adjustment.ApprovedAt.HasValue || revisionMode),
                CanReviewTickets = canReviewTickets
            };

            await PopulateFuelTicketImpactAsync(model, ct);
            return model;
        }

        public async Task<ServiceResult<FuelPriceAdjustmentViewModel>> RecalculateFuelReviewAsync(
            FuelPriceReviewActionRequest request,
            string userId,
            bool canApprove,
            CancellationToken ct)
        {
            var validationError = ValidateFuelHeader(request.EffectiveDate, request.PriceChangePerLiter, request.Remarks);
            if (validationError != null)
            {
                return ServiceResult<FuelPriceAdjustmentViewModel>.Failure(validationError);
            }

            var adjustment = await _db.MsapFuelPriceAdjustments
                .SingleOrDefaultAsync(x => x.FuelPriceAdjustmentId == request.Id && x.Company == MsapConstants.Company_MMSI, ct);
            if (adjustment == null)
            {
                return ServiceResult<FuelPriceAdjustmentViewModel>.Failure("Weekly fuel update not found.");
            }

            var isApproved = adjustment.ApprovedAt.HasValue;
            if (isApproved && !canApprove)
            {
                return ServiceResult<FuelPriceAdjustmentViewModel>.Failure("Approval permission is required to adjust an approved fuel update.");
            }

            var actor = await _db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId && u.IsActive, ct);
            if (actor == null || string.IsNullOrWhiteSpace(actor.Name))
            {
                return ServiceResult<FuelPriceAdjustmentViewModel>.Failure("Unable to resolve current user.");
            }

            var existingRows = JsonSerializer.Deserialize<List<FuelPriceAdjustmentRowViewModel>>(adjustment.RowsJson) ?? [];
            var normalizedDelta = decimal.Round(request.PriceChangePerLiter, 2, MidpointRounding.AwayFromZero);

            List<FuelPriceAdjustmentRowViewModel> rebuiltRows;
            if (isApproved)
            {
                // Always recalculate revisions from original pre-update baselines so typos never compound.
                rebuiltRows = await BuildFuelCandidateRowsAsync(request.EffectiveDate, normalizedDelta, existingRows, ct);
            }
            else
            {
                rebuiltRows = await BuildFuelCandidateRowsAsync(request.EffectiveDate, normalizedDelta, null, ct);
                // Preserve prior checkbox selections by row key.
                var prevSelected = existingRows.ToDictionary(
                    r => (r.RateKind, r.CustomerId, r.TerminalId, r.ServiceId, MsapConstants.NormalizeTariffVesselType(r.VesselType)),
                    r => r.Selected);
                foreach (var row in rebuiltRows)
                {
                    var key = (row.RateKind, row.CustomerId, row.TerminalId, row.ServiceId, MsapConstants.NormalizeTariffVesselType(row.VesselType));
                    if (prevSelected.TryGetValue(key, out var wasSelected))
                    {
                        row.Selected = wasSelected;
                    }
                }
            }

            var priorCumulative = await _db.MsapFuelPriceAdjustments.AsNoTracking()
                .Where(x => x.Company == MsapConstants.Company_MMSI
                    && x.ApprovedAt != null
                    && x.FuelPriceAdjustmentId != adjustment.FuelPriceAdjustmentId)
                .SumAsync(x => (decimal?)x.PriceChangePerLiter, ct) ?? 0m;

            if (!isApproved)
            {
                adjustment.EffectiveDate = request.EffectiveDate;
                adjustment.PriceChangePerLiter = normalizedDelta;
                adjustment.CumulativePerLiter = decimal.Round(priorCumulative + normalizedDelta, 2, MidpointRounding.AwayFromZero);
                adjustment.Remarks = string.IsNullOrWhiteSpace(request.Remarks) ? null : request.Remarks.Trim();
                adjustment.AffectedRowCount = rebuiltRows.Count;
                adjustment.RowsJson = JsonSerializer.Serialize(rebuiltRows);
                adjustment.UpdatedBy = actor.Name.Trim();
                adjustment.UpdatedAt = DateTimeHelper.GetCurrentPhilippineTime();
                await _db.SaveChangesAsync(ct);
            }

            var preview = new FuelPriceAdjustmentViewModel
            {
                Adjustment = new FuelPriceAdjustment
                {
                    FuelPriceAdjustmentId = adjustment.FuelPriceAdjustmentId,
                    Company = adjustment.Company,
                    EffectiveDate = request.EffectiveDate,
                    PriceChangePerLiter = normalizedDelta,
                    CumulativePerLiter = decimal.Round(priorCumulative + normalizedDelta, 2, MidpointRounding.AwayFromZero),
                    Remarks = string.IsNullOrWhiteSpace(request.Remarks) ? null : request.Remarks.Trim(),
                    Revision = adjustment.Revision,
                    CreatedBy = adjustment.CreatedBy,
                    CreatedAt = adjustment.CreatedAt,
                    ApprovedBy = adjustment.ApprovedBy,
                    ApprovedAt = adjustment.ApprovedAt,
                    AffectedRowCount = rebuiltRows.Count
                },
                Rows = rebuiltRows,
                PriorCumulativePerLiter = priorCumulative,
                IsRevisionMode = isApproved,
                CanEdit = true,
                CanApprove = canApprove
            };

            return ServiceResult<FuelPriceAdjustmentViewModel>.Success(preview, "Recalculated affected rates.");
        }

        public async Task<ServiceResult> SaveFuelDraftEditsAsync(FuelPriceReviewActionRequest request, string userId, CancellationToken ct)
        {
            var validationError = ValidateFuelHeader(request.EffectiveDate, request.PriceChangePerLiter, request.Remarks);
            if (validationError != null)
            {
                return ServiceResult.Failure(validationError);
            }

            var adjustment = await _db.MsapFuelPriceAdjustments
                .SingleOrDefaultAsync(x => x.FuelPriceAdjustmentId == request.Id && x.Company == MsapConstants.Company_MMSI, ct);
            if (adjustment == null)
            {
                return ServiceResult.Failure("Weekly fuel update not found.");
            }
            if (adjustment.ApprovedAt.HasValue)
            {
                return ServiceResult.Failure("Approved fuel updates must be saved by approving a revision.");
            }

            var actor = await _db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId && u.IsActive, ct);
            if (actor == null || string.IsNullOrWhiteSpace(actor.Name))
            {
                return ServiceResult.Failure("Unable to resolve current user.");
            }

            var rows = JsonSerializer.Deserialize<List<FuelPriceAdjustmentRowViewModel>>(adjustment.RowsJson) ?? [];
            var rowError = ApplyRowEdits(rows, request.Rows);
            if (rowError != null)
            {
                return ServiceResult.Failure(rowError);
            }

            var priorCumulative = await _db.MsapFuelPriceAdjustments.AsNoTracking()
                .Where(x => x.Company == MsapConstants.Company_MMSI && x.ApprovedAt != null)
                .SumAsync(x => (decimal?)x.PriceChangePerLiter, ct) ?? 0m;

            adjustment.EffectiveDate = request.EffectiveDate;
            adjustment.PriceChangePerLiter = decimal.Round(request.PriceChangePerLiter, 2, MidpointRounding.AwayFromZero);
            adjustment.CumulativePerLiter = decimal.Round(priorCumulative + adjustment.PriceChangePerLiter, 2, MidpointRounding.AwayFromZero);
            adjustment.Remarks = string.IsNullOrWhiteSpace(request.Remarks) ? null : request.Remarks.Trim();
            adjustment.AffectedRowCount = rows.Count(r => r.Selected);
            adjustment.RowsJson = JsonSerializer.Serialize(rows);
            adjustment.UpdatedBy = actor.Name.Trim();
            adjustment.UpdatedAt = DateTimeHelper.GetCurrentPhilippineTime();

            await _db.SaveChangesAsync(ct);
            return ServiceResult.Success("Draft saved.");
        }

        public async Task<ServiceResult> ApproveFuelAdjustmentAsync(FuelPriceReviewActionRequest request, string userId, CancellationToken ct)
        {
            var validationError = ValidateFuelHeader(request.EffectiveDate, request.PriceChangePerLiter, request.Remarks);
            if (validationError != null)
            {
                return ServiceResult.Failure(validationError);
            }

            var actor = await _db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId && u.IsActive, ct);
            if (actor == null || string.IsNullOrWhiteSpace(actor.Name) || actor.Name.Trim().Length > 255)
            {
                return ServiceResult.Failure("The account needs a full name of up to 255 characters before approving rate changes.");
            }

            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            await _db.AcquireAdvisoryXactLockAsync(MsapLockExtensions.RateTableActivation, ct);

            var adjustment = await _db.MsapFuelPriceAdjustments
                .SingleOrDefaultAsync(x => x.FuelPriceAdjustmentId == request.Id && x.Company == MsapConstants.Company_MMSI, ct);
            if (adjustment == null)
            {
                return ServiceResult.Failure("Weekly fuel update not found.");
            }

            var isRevision = adjustment.ApprovedAt.HasValue;
            var previousDelta = adjustment.PriceChangePerLiter;
            var previousDate = adjustment.EffectiveDate;
            var normalizedDelta = decimal.Round(request.PriceChangePerLiter, 2, MidpointRounding.AwayFromZero);

            var storedRows = JsonSerializer.Deserialize<List<FuelPriceAdjustmentRowViewModel>>(adjustment.RowsJson) ?? [];
            List<FuelPriceAdjustmentRowViewModel> rows;
            if (isRevision)
            {
                rows = await BuildFuelCandidateRowsAsync(request.EffectiveDate, normalizedDelta, storedRows, ct);
            }
            else if (adjustment.EffectiveDate != request.EffectiveDate || adjustment.PriceChangePerLiter != normalizedDelta)
            {
                rows = await BuildFuelCandidateRowsAsync(request.EffectiveDate, normalizedDelta, null, ct);
            }
            else
            {
                rows = storedRows;
            }

            var rowError = ApplyRowEdits(rows, request.Rows);
            if (rowError != null)
            {
                return ServiceResult.Failure(rowError);
            }

            var now = DateTimeHelper.GetCurrentPhilippineTime();
            var actorName = actor.Name.Trim();
            var selectedRows = rows.Where(r => r.Selected).ToList();

            var activatedBafRows = new List<RateUploadRowViewModel>();
            var activatedTariffRows = new List<RateUploadRowViewModel>();

            if (selectedRows.Count > 0)
            {
                var customerIds = selectedRows.Select(r => r.CustomerId).Distinct().ToList();
                var terminalIds = selectedRows.Select(r => r.TerminalId).Distinct().ToList();
                var serviceIds = selectedRows.Select(r => r.ServiceId).Distinct().ToList();

                var existingBafs = await _db.MsapBafRates
                    .Where(r => r.AsOfDate == request.EffectiveDate
                        && customerIds.Contains(r.CustomerId)
                        && terminalIds.Contains(r.TerminalId)
                        && serviceIds.Contains(r.ServiceId))
                    .ToListAsync(ct);

                var existingTariffs = await _db.MsapTariffRates
                    .Where(r => r.AsOfDate == request.EffectiveDate
                        && customerIds.Contains(r.CustomerId)
                        && terminalIds.Contains(r.TerminalId)
                        && serviceIds.Contains(r.ServiceId))
                    .ToListAsync(ct);

                var baselineBafIds = selectedRows
                    .Where(r => r.RateKind == RateTableKind.BAF && r.BaselineRateId.HasValue)
                    .Select(r => r.BaselineRateId!.Value)
                    .Distinct()
                    .ToList();
                var baselineBafWaive = baselineBafIds.Count > 0
                    ? await _db.MsapBafRates.AsNoTracking()
                        .Where(r => baselineBafIds.Contains(r.BafRateId))
                        .ToDictionaryAsync(r => r.BafRateId, r => r.WaiveMinimumHours, ct)
                    : new Dictionary<int, bool>();

                var baselineTariffIds = selectedRows
                    .Where(r => r.RateKind == RateTableKind.Tariff && r.BaselineRateId.HasValue)
                    .Select(r => r.BaselineRateId!.Value)
                    .Distinct()
                    .ToList();
                var baselineTariffSplit = baselineTariffIds.Count > 0
                    ? await _db.MsapTariffRates.AsNoTracking()
                        .Where(r => baselineTariffIds.Contains(r.TariffRateId))
                        .ToDictionaryAsync(r => r.TariffRateId, r => r.SplitAcrossScheduleTickets, ct)
                    : new Dictionary<int, bool>();

                foreach (var row in selectedRows)
                {
                    if (row.RateKind == RateTableKind.BAF)
                    {
                        var existing = (row.ExistingRateId.HasValue
                                ? existingBafs.FirstOrDefault(r => r.BafRateId == row.ExistingRateId.Value)
                                : null)
                            ?? existingBafs.FirstOrDefault(r =>
                                r.CustomerId == row.CustomerId
                                && r.TerminalId == row.TerminalId
                                && r.ServiceId == row.ServiceId
                                && r.AsOfDate == request.EffectiveDate);

                        if (existing == null)
                        {
                            existing = new BafRate
                            {
                                CustomerId = row.CustomerId,
                                PortId = row.PortId,
                                TerminalId = row.TerminalId,
                                ServiceId = row.ServiceId,
                                AsOfDate = request.EffectiveDate,
                                WaiveMinimumHours = row.BaselineRateId.HasValue && baselineBafWaive.GetValueOrDefault(row.BaselineRateId.Value),
                                CreatedBy = actorName,
                                CreatedDate = now
                            };
                            _db.MsapBafRates.Add(existing);
                            existingBafs.Add(existing);
                        }

                        existing.Amount = row.ProposedAmount;
                        existing.FuelFactorLiters = row.FuelFactorLiters;
                        existing.UpdateBy = actorName;
                        existing.UpdateDate = now;
                        existing.ApprovedBy = actorName;
                        existing.ApprovedAt = now;

                        activatedBafRows.Add(new RateUploadRowViewModel
                        {
                            CustomerId = row.CustomerId,
                            PortId = row.PortId,
                            TerminalId = row.TerminalId,
                            ServiceId = row.ServiceId,
                            EffectiveDate = request.EffectiveDate,
                            Amount = row.ProposedAmount,
                            Selected = true
                        });
                    }
                    else
                    {
                        var normVesselType = MsapConstants.NormalizeTariffVesselType(row.VesselType);
                        var existing = (row.ExistingRateId.HasValue
                                ? existingTariffs.FirstOrDefault(r => r.TariffRateId == row.ExistingRateId.Value)
                                : null)
                            ?? existingTariffs.FirstOrDefault(r =>
                                r.CustomerId == row.CustomerId
                                && r.TerminalId == row.TerminalId
                                && r.ServiceId == row.ServiceId
                                && r.AsOfDate == request.EffectiveDate
                                && r.VesselType == normVesselType);

                        if (existing == null)
                        {
                            existing = new TariffRate
                            {
                                CustomerId = row.CustomerId,
                                PortId = row.PortId,
                                TerminalId = row.TerminalId,
                                ServiceId = row.ServiceId,
                                VesselType = normVesselType,
                                AsOfDate = request.EffectiveDate,
                                SplitAcrossScheduleTickets = row.BaselineRateId.HasValue && baselineTariffSplit.GetValueOrDefault(row.BaselineRateId.Value),
                                CreatedBy = actorName,
                                CreatedDate = now
                            };
                            _db.MsapTariffRates.Add(existing);
                            existingTariffs.Add(existing);
                        }

                        existing.Dispatch = row.ProposedAmount;
                        existing.FuelFactorLiters = row.FuelFactorLiters;
                        existing.UpdateBy = actorName;
                        existing.UpdateDate = now;
                        existing.ApprovedBy = actorName;
                        existing.ApprovedAt = now;

                        activatedTariffRows.Add(new RateUploadRowViewModel
                        {
                            CustomerId = row.CustomerId,
                            PortId = row.PortId,
                            TerminalId = row.TerminalId,
                            ServiceId = row.ServiceId,
                            VesselType = normVesselType,
                            EffectiveDate = request.EffectiveDate,
                            Amount = row.ProposedAmount,
                            Selected = true
                        });
                    }
                }

                await _db.SaveChangesAsync(ct);

                // Record newly generated rate IDs on the snapshot for future post-approval corrections.
                foreach (var row in selectedRows)
                {
                    if (row.RateKind == RateTableKind.BAF)
                    {
                        var matched = existingBafs.FirstOrDefault(r =>
                            r.CustomerId == row.CustomerId
                            && r.TerminalId == row.TerminalId
                            && r.ServiceId == row.ServiceId
                            && r.AsOfDate == request.EffectiveDate);
                        if (matched != null)
                        {
                            row.ExistingRateId = matched.BafRateId;
                        }
                    }
                    else
                    {
                        var normVesselType = MsapConstants.NormalizeTariffVesselType(row.VesselType);
                        var matched = existingTariffs.FirstOrDefault(r =>
                            r.CustomerId == row.CustomerId
                            && r.TerminalId == row.TerminalId
                            && r.ServiceId == row.ServiceId
                            && r.AsOfDate == request.EffectiveDate
                            && r.VesselType == normVesselType);
                        if (matched != null)
                        {
                            row.ExistingRateId = matched.TariffRateId;
                        }
                    }
                }
            }

            adjustment.EffectiveDate = request.EffectiveDate;
            adjustment.PriceChangePerLiter = normalizedDelta;
            adjustment.Remarks = string.IsNullOrWhiteSpace(request.Remarks) ? null : request.Remarks.Trim();
            adjustment.AffectedRowCount = selectedRows.Count;
            adjustment.RowsJson = JsonSerializer.Serialize(rows);
            adjustment.UpdatedBy = actorName;
            adjustment.UpdatedAt = now;
            if (isRevision)
            {
                adjustment.Revision += 1;
            }
            else
            {
                adjustment.ApprovedByUserId = actor.Id;
                adjustment.ApprovedBy = actorName;
                adjustment.ApprovedAt = now;
            }

            await _db.SaveChangesAsync(ct);
            await RecomputeApprovedFuelCumulativesAsync(ct);

            var auditAction = isRevision
                ? $"Revised Weekly Fuel Update (Rev {adjustment.Revision}) for {request.EffectiveDate:yyyy-MM-dd}: {previousDate:yyyy-MM-dd} ({previousDelta:+0.00;-0.00;0.00}/L) -> {request.EffectiveDate:yyyy-MM-dd} ({normalizedDelta:+0.00;-0.00;0.00}/L), {selectedRows.Count} rate(s) updated."
                : $"Approved Weekly Fuel Update for {request.EffectiveDate:yyyy-MM-dd}: {normalizedDelta:+0.00;-0.00;0.00}/L (Cumulative: {adjustment.CumulativePerLiter:N2}/L), {selectedRows.Count} rate(s) activated.";

            _db.AuditTrails.Add(new AuditTrail(actor.UserName ?? actor.Id, auditAction, "Weekly Fuel Price Update", referenceNumber: adjustment.FuelPriceAdjustmentId.ToString())
            {
                UserId = actor.Id,
                ActorName = actorName
            });

            if (activatedBafRows.Count > 0)
            {
                var syntheticUpload = new RateUpload
                {
                    RateUploadId = adjustment.FuelPriceAdjustmentId,
                    RateKind = RateTableKind.BAF,
                    UploadedBy = actorName
                };
                await AutoRecalculateEligibleTicketsAsync(syntheticUpload, activatedBafRows, actor, ct);
            }
            if (activatedTariffRows.Count > 0)
            {
                var syntheticUpload = new RateUpload
                {
                    RateUploadId = adjustment.FuelPriceAdjustmentId,
                    RateKind = RateTableKind.Tariff,
                    UploadedBy = actorName
                };
                await AutoRecalculateEligibleTicketsAsync(syntheticUpload, activatedTariffRows, actor, ct);
            }

            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            var msg = normalizedDelta == 0m && selectedRows.Count == 0
                ? $"Weekly fuel update for {request.EffectiveDate:dd MMM yyyy} recorded at ₱0.00/L."
                : isRevision
                    ? $"Weekly fuel update revised (Rev {adjustment.Revision}) and {selectedRows.Count} rate(s) updated. Eligible unbilled tickets were recalculated."
                    : $"Weekly fuel update approved and {selectedRows.Count} rate(s) activated. Eligible unbilled tickets were recalculated.";

            return ServiceResult.Success(msg);
        }

        private async Task RecomputeApprovedFuelCumulativesAsync(CancellationToken ct)
        {
            var approved = await _db.MsapFuelPriceAdjustments
                .Where(x => x.Company == MsapConstants.Company_MMSI && x.ApprovedAt != null)
                .OrderBy(x => x.EffectiveDate)
                .ThenBy(x => x.ApprovedAt)
                .ThenBy(x => x.FuelPriceAdjustmentId)
                .ToListAsync(ct);

            var running = 0m;
            foreach (var item in approved)
            {
                running = decimal.Round(running + item.PriceChangePerLiter, 2, MidpointRounding.AwayFromZero);
                item.CumulativePerLiter = running;
            }
            await _db.SaveChangesAsync(ct);
        }

        private static async Task<int> CountOptedInFuelRatesAsync(MsapDbContext db, DateOnly asOf, CancellationToken ct)
        {
            var bafCount = (await db.MsapBafRates.AsNoTracking()
                .Where(r => r.Customer.Company == MsapConstants.Company_MMSI && r.AsOfDate <= asOf)
                .Select(r => new { r.CustomerId, r.TerminalId, r.ServiceId, r.AsOfDate, r.BafRateId, r.FuelFactorLiters })
                .ToListAsync(ct))
                .GroupBy(r => (r.CustomerId, r.TerminalId, r.ServiceId))
                .Select(g => g.OrderByDescending(x => x.AsOfDate).ThenByDescending(x => x.BafRateId).First())
                .Count(x => x.FuelFactorLiters is > 0m);

            var tariffCount = (await db.MsapTariffRates.AsNoTracking()
                .Where(r => r.Customer.Company == MsapConstants.Company_MMSI && r.AsOfDate <= asOf)
                .Select(r => new { r.CustomerId, r.TerminalId, r.ServiceId, r.VesselType, r.AsOfDate, r.TariffRateId, r.FuelFactorLiters })
                .ToListAsync(ct))
                .GroupBy(r => (r.CustomerId, r.TerminalId, r.ServiceId, r.VesselType))
                .Select(g => g.OrderByDescending(x => x.AsOfDate).ThenByDescending(x => x.TariffRateId).First())
                .Count(x => x.FuelFactorLiters is > 0m);

            return bafCount + tariffCount;
        }

        private async Task<List<FuelPriceAdjustmentRowViewModel>> BuildFuelCandidateRowsAsync(
            DateOnly effectiveDate,
            decimal priceChangePerLiter,
            List<FuelPriceAdjustmentRowViewModel>? revisionBaselines,
            CancellationToken ct)
        {
            var rows = new List<FuelPriceAdjustmentRowViewModel>();

            if (revisionBaselines != null)
            {
                var customerIds = revisionBaselines.Select(r => r.CustomerId).Distinct().ToList();
                var bafsOnDate = await _db.MsapBafRates.AsNoTracking()
                    .Where(r => r.AsOfDate == effectiveDate && customerIds.Contains(r.CustomerId))
                    .Select(r => new { r.BafRateId, r.CustomerId, r.TerminalId, r.ServiceId })
                    .ToListAsync(ct);
                var tariffsOnDate = await _db.MsapTariffRates.AsNoTracking()
                    .Where(r => r.AsOfDate == effectiveDate && customerIds.Contains(r.CustomerId))
                    .Select(r => new { r.TariffRateId, r.CustomerId, r.TerminalId, r.ServiceId, r.VesselType })
                    .ToListAsync(ct);

                var rowNum = 1;
                foreach (var src in revisionBaselines)
                {
                    var delta = decimal.Round(priceChangePerLiter * src.FuelFactorLiters, 2, MidpointRounding.AwayFromZero);
                    var proposed = Math.Max(0m, decimal.Round(src.BaselineAmount + delta, 2, MidpointRounding.AwayFromZero));
                    int? existingId = src.RateKind == RateTableKind.BAF
                        ? bafsOnDate.FirstOrDefault(r => r.CustomerId == src.CustomerId && r.TerminalId == src.TerminalId && r.ServiceId == src.ServiceId)?.BafRateId
                        : tariffsOnDate.FirstOrDefault(r => r.CustomerId == src.CustomerId && r.TerminalId == src.TerminalId && r.ServiceId == src.ServiceId && r.VesselType == MsapConstants.NormalizeTariffVesselType(src.VesselType))?.TariffRateId;

                    rows.Add(new FuelPriceAdjustmentRowViewModel
                    {
                        RowNumber = rowNum++,
                        RateKind = src.RateKind,
                        CustomerId = src.CustomerId,
                        CustomerCode = src.CustomerCode,
                        CustomerName = src.CustomerName,
                        PortId = src.PortId,
                        PortName = src.PortName,
                        TerminalId = src.TerminalId,
                        TerminalName = src.TerminalName,
                        ServiceId = src.ServiceId,
                        ServiceName = src.ServiceName,
                        VesselType = src.VesselType,
                        FuelFactorLiters = src.FuelFactorLiters,
                        BaselineRateId = src.BaselineRateId,
                        BaselineDate = src.BaselineDate,
                        BaselineAmount = src.BaselineAmount,
                        ExistingRateId = existingId ?? src.ExistingRateId,
                        DeltaAmount = delta,
                        ProposedAmount = proposed,
                        Selected = src.Selected,
                        IsManuallyEdited = false
                    });
                }

                return rows;
            }

            var bafHistory = await _db.MsapBafRates.AsNoTracking()
                .Include(r => r.Customer)
                .Include(r => r.Port)
                .Include(r => r.Terminal)
                .Include(r => r.Service)
                .Where(r => r.Customer.Company == MsapConstants.Company_MMSI && r.AsOfDate <= effectiveDate)
                .ToListAsync(ct);

            foreach (var group in bafHistory.GroupBy(r => (r.CustomerId, r.TerminalId, r.ServiceId)))
            {
                var ordered = group.OrderByDescending(r => r.AsOfDate).ThenByDescending(r => r.BafRateId).ToList();
                var latest = ordered[0];
                if (latest.FuelFactorLiters is not > 0m)
                {
                    continue;
                }

                var onDate = ordered.FirstOrDefault(r => r.AsOfDate == effectiveDate);
                var baseline = ordered.FirstOrDefault(r => r.AsOfDate < effectiveDate) ?? latest;
                var factor = latest.FuelFactorLiters.Value;
                var delta = decimal.Round(priceChangePerLiter * factor, 2, MidpointRounding.AwayFromZero);
                var proposed = Math.Max(0m, decimal.Round(baseline.Amount + delta, 2, MidpointRounding.AwayFromZero));

                rows.Add(new FuelPriceAdjustmentRowViewModel
                {
                    RateKind = RateTableKind.BAF,
                    CustomerId = latest.CustomerId,
                    CustomerCode = latest.Customer.CustomerCode,
                    CustomerName = latest.Customer.CustomerName,
                    PortId = latest.PortId,
                    PortName = latest.Port.PortName,
                    TerminalId = latest.TerminalId,
                    TerminalName = latest.Terminal.TerminalName,
                    ServiceId = latest.ServiceId,
                    ServiceName = latest.Service.ServiceName,
                    FuelFactorLiters = factor,
                    BaselineRateId = baseline.BafRateId,
                    BaselineDate = baseline.AsOfDate,
                    BaselineAmount = baseline.Amount,
                    ExistingRateId = onDate?.BafRateId,
                    DeltaAmount = delta,
                    ProposedAmount = proposed,
                    Selected = true
                });
            }

            var tariffHistory = await _db.MsapTariffRates.AsNoTracking()
                .Include(r => r.Customer)
                .Include(r => r.Port)
                .Include(r => r.Terminal)
                .Include(r => r.Service)
                .Where(r => r.Customer.Company == MsapConstants.Company_MMSI && r.AsOfDate <= effectiveDate)
                .ToListAsync(ct);

            foreach (var group in tariffHistory.GroupBy(r => (r.CustomerId, r.TerminalId, r.ServiceId, r.VesselType)))
            {
                var ordered = group.OrderByDescending(r => r.AsOfDate).ThenByDescending(r => r.TariffRateId).ToList();
                var latest = ordered[0];
                if (latest.FuelFactorLiters is not > 0m)
                {
                    continue;
                }

                var onDate = ordered.FirstOrDefault(r => r.AsOfDate == effectiveDate);
                var baseline = ordered.FirstOrDefault(r => r.AsOfDate < effectiveDate) ?? latest;
                var factor = latest.FuelFactorLiters.Value;
                var delta = decimal.Round(priceChangePerLiter * factor, 2, MidpointRounding.AwayFromZero);
                var proposed = Math.Max(0m, decimal.Round(baseline.Dispatch + delta, 2, MidpointRounding.AwayFromZero));

                rows.Add(new FuelPriceAdjustmentRowViewModel
                {
                    RateKind = RateTableKind.Tariff,
                    CustomerId = latest.CustomerId,
                    CustomerCode = latest.Customer.CustomerCode,
                    CustomerName = latest.Customer.CustomerName,
                    PortId = latest.PortId,
                    PortName = latest.Port.PortName,
                    TerminalId = latest.TerminalId,
                    TerminalName = latest.Terminal.TerminalName,
                    ServiceId = latest.ServiceId,
                    ServiceName = latest.Service.ServiceName,
                    VesselType = latest.VesselType,
                    FuelFactorLiters = factor,
                    BaselineRateId = baseline.TariffRateId,
                    BaselineDate = baseline.AsOfDate,
                    BaselineAmount = baseline.Dispatch,
                    ExistingRateId = onDate?.TariffRateId,
                    DeltaAmount = delta,
                    ProposedAmount = proposed,
                    Selected = true
                });
            }

            rows = rows
                .OrderBy(r => r.RateKind)
                .ThenBy(r => r.CustomerName)
                .ThenBy(r => r.TerminalName)
                .ThenBy(r => r.ServiceName)
                .ThenBy(r => r.VesselType)
                .ToList();

            for (var i = 0; i < rows.Count; i++)
            {
                rows[i].RowNumber = i + 1;
            }

            return rows;
        }

        private async Task PopulateFuelTicketImpactAsync(FuelPriceAdjustmentViewModel model, CancellationToken ct)
        {
            var selected = model.Rows.Where(r => r.Selected).ToList();
            if (selected.Count == 0)
            {
                return;
            }

            var customerIds = selected.Select(r => r.CustomerId).Distinct().ToList();
            var effectiveDate = model.Adjustment.EffectiveDate;

            var billedCandidates = await _db.MsapDispatchTickets.AsNoTracking()
                .Include(t => t.Billing)
                .Where(t => customerIds.Contains(t.CustomerId)
                    && t.Customer.Company == MsapConstants.Company_MMSI
                    && t.DateLeft >= effectiveDate
                    && t.Status != MsapConstants.DispatchTicketStatus.Deleted
                    && (t.BillingId != null || (t.CustomerOrderSlipId != null && _db.MsapBillings.Any(b => b.CustomerOrderSlipId == t.CustomerOrderSlipId))))
                .OrderByDescending(t => t.DateLeft)
                .ThenByDescending(t => t.DispatchTicketId)
                .Select(t => new { t.DispatchNumber, BillNo = t.Billing != null ? t.Billing.MsapBillingNumber : null, t.CustomerId, t.TerminalId, t.ServiceId })
                .ToListAsync(ct);

            var rowKeys = selected.Select(r => (r.CustomerId, r.TerminalId, r.ServiceId)).ToHashSet();
            var matchedBilled = billedCandidates.Where(t => rowKeys.Contains((t.CustomerId, t.TerminalId, t.ServiceId))).ToList();
            model.BilledTicketImpactCount = matchedBilled.Count;
            model.BilledTicketSample = matchedBilled
                .Take(10)
                .Select(t => string.IsNullOrWhiteSpace(t.BillNo) ? $"DT #{t.DispatchNumber}" : $"DT #{t.DispatchNumber} (Bill {t.BillNo})")
                .ToList();

            var unbilledCandidates = await _db.MsapDispatchTickets.AsNoTracking()
                .Include(t => t.CustomerOrderSlip)
                .Include(t => t.Vessel)
                .Where(t => customerIds.Contains(t.CustomerId)
                    && t.Customer.Company == MsapConstants.Company_MMSI
                    && t.DateLeft >= effectiveDate
                    && t.CustomerOrderSlipId != null
                    && t.BillingId == null
                    && t.CustomerOrderSlip!.Status == MsapConstants.CustomerOrderSlipStatus.Open
                    && (t.Status == MsapConstants.DispatchTicketStatus.ForBilling || t.Status == MsapConstants.DispatchTicketStatus.AwaitingRate)
                    && !_db.MsapBillings.Any(b => b.CustomerOrderSlipId == t.CustomerOrderSlipId))
                .OrderByDescending(t => t.DateLeft)
                .ThenByDescending(t => t.DispatchTicketId)
                .Take(201)
                .ToListAsync(ct);

            model.ImpactLimitReached = unbilledCandidates.Count > 200;
            foreach (var ticket in unbilledCandidates.Take(200))
            {
                if (!rowKeys.Contains((ticket.CustomerId, ticket.TerminalId, ticket.ServiceId)))
                {
                    continue;
                }

                var bafRow = selected.FirstOrDefault(r =>
                    r.RateKind == RateTableKind.BAF
                    && r.CustomerId == ticket.CustomerId
                    && r.TerminalId == ticket.TerminalId
                    && r.ServiceId == ticket.ServiceId);

                var ticketVesselType = MsapConstants.NormalizeTariffVesselType(ticket.Vessel?.VesselType);
                var tariffRow = selected.FirstOrDefault(r =>
                        r.RateKind == RateTableKind.Tariff
                        && r.CustomerId == ticket.CustomerId
                        && r.TerminalId == ticket.TerminalId
                        && r.ServiceId == ticket.ServiceId
                        && MsapConstants.NormalizeTariffVesselType(r.VesselType) == ticketVesselType)
                    ?? selected.FirstOrDefault(r =>
                        r.RateKind == RateTableKind.Tariff
                        && r.CustomerId == ticket.CustomerId
                        && r.TerminalId == ticket.TerminalId
                        && r.ServiceId == ticket.ServiceId
                        && r.VesselType == null);

                if (bafRow == null && tariffRow == null)
                {
                    continue;
                }

                model.AffectedUnbilledTickets.Add(new TicketChargeReviewViewModel
                {
                    DispatchTicketId = ticket.DispatchTicketId,
                    CustomerOrderSlipId = ticket.CustomerOrderSlipId!.Value,
                    TicketNumber = ticket.DispatchNumber,
                    CosNumber = ticket.CustomerOrderSlip!.CustomerOrderSlipNumber,
                    HasSavedCharges = ticket.Status == MsapConstants.DispatchTicketStatus.ForBilling,
                    SavedBafRate = ticket.BAFRate,
                    ProposedBafRate = bafRow?.ProposedAmount ?? ticket.BAFRate,
                    SavedTariffRate = ticket.DispatchRate,
                    ProposedTariffRate = tariffRow?.ProposedAmount ?? ticket.DispatchRate
                });
            }
        }

        private static string? ValidateFuelHeader(DateOnly effectiveDate, decimal priceChangePerLiter, string? remarks)
        {
            if (effectiveDate.Year is < 1900 or > 9998)
            {
                return "Enter a valid effective date between 1900 and 9998.";
            }
            if (priceChangePerLiter < -500m || priceChangePerLiter > 500m || decimal.Round(priceChangePerLiter, 2) != priceChangePerLiter)
            {
                return "Fuel price change per liter must be between -500.00 and +500.00 with at most 2 decimal places.";
            }
            if (!string.IsNullOrEmpty(remarks) && remarks.Length > 500)
            {
                return "Remarks cannot exceed 500 characters.";
            }
            return null;
        }

        private static string? ApplyRowEdits(List<FuelPriceAdjustmentRowViewModel> rows, List<FuelPriceRowEditInput> edits)
        {
            if (edits.Count == 0)
            {
                return null;
            }

            var editMap = edits.ToDictionary(e => e.RowNumber);
            foreach (var row in rows)
            {
                if (!editMap.TryGetValue(row.RowNumber, out var edit))
                {
                    continue;
                }

                if (edit.ProposedAmount < 0m || edit.ProposedAmount > 99999999999999.99m || decimal.Round(edit.ProposedAmount, 2) != edit.ProposedAmount)
                {
                    return $"Row {row.RowNumber} ({row.CustomerName}): enter a nonnegative amount with at most 2 decimal places.";
                }

                row.Selected = edit.Selected;
                var expectedAuto = Math.Max(0m, decimal.Round(row.BaselineAmount + row.DeltaAmount, 2, MidpointRounding.AwayFromZero));
                row.IsManuallyEdited = edit.ProposedAmount != expectedAuto;
                row.ProposedAmount = edit.ProposedAmount;
            }

            return null;
        }
    }
}
