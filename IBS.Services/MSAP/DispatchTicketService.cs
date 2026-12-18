using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using IBS.DataAccess.MSAP.Repository.IRepository;
using IBS.Models.MSAP;
using IBS.Models.MSAP.ViewModels;
using IBS.Utility.MSAP.Constants;
using IBS.Utility.MSAP.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Logging;

namespace IBS.Services.MSAP
{
    public class DispatchTicketService(
        IUnitOfWork unitOfWork,
        ICloudStorageService cloudStorageService,
        ILogger<DispatchTicketService> logger)
    {
        public async Task<DispatchTicket?> GetDispatchTicketByIdAsync(int id, CancellationToken cancellationToken)
        {
            return await unitOfWork.DispatchTicket.GetDispatchTicketWithDetailsAsync(id, cancellationToken);
        }

        public async Task<DispatchTicketViewModel> PopulateDispatchTicketViewModelAsync(DispatchTicketViewModel? viewModel, int? customerOrderSlipId, CancellationToken cancellationToken)
        {
            viewModel ??= new DispatchTicketViewModel();

            if (customerOrderSlipId.HasValue)
            {
                var customerOrderSlip = await unitOfWork.CustomerOrderSlip.GetAsync(j => j.CustomerOrderSlipId == customerOrderSlipId.Value, cancellationToken);
                if (customerOrderSlip != null)
                {
                    viewModel.CustomerOrderSlipId = customerOrderSlipId;
                    viewModel.CustomerId = customerOrderSlip.CustomerId;
                    viewModel.VesselId = customerOrderSlip.VesselId;
                    viewModel.PortId = customerOrderSlip.PortId;
                    viewModel.TerminalId = customerOrderSlip.TerminalId;
                    viewModel.VoyageNumber = customerOrderSlip.VoyageNumber;
                    viewModel.COSNumber = customerOrderSlip.CustomerOrderSlipNumber;
                    var today = DateOnly.FromDateTime(DateTimeHelper.GetCurrentPhilippineTime());
                    viewModel.Date = viewModel.VesselScheduleServiceEntryId.HasValue
                        ? viewModel.Date == default ? today : viewModel.Date
                        : customerOrderSlip.Date;

                    if (!viewModel.DispatchTicketId.HasValue)
                    {
                        var plannedStartDate = customerOrderSlip.PlannedStartTime.HasValue
                            ? DateOnly.FromDateTime(customerOrderSlip.PlannedStartTime.Value)
                            : (DateOnly?)null;
                        var plannedEndDate = customerOrderSlip.PlannedEndTime.HasValue
                            ? DateOnly.FromDateTime(customerOrderSlip.PlannedEndTime.Value)
                            : (DateOnly?)null;

                        var defaultStartDate = plannedStartDate.HasValue && plannedStartDate.Value <= today
                            ? plannedStartDate.Value
                            : viewModel.Date <= today ? viewModel.Date : today;

                        var defaultEndDate = plannedEndDate.HasValue
                            && plannedEndDate.Value >= defaultStartDate
                            && plannedEndDate.Value <= today
                            ? plannedEndDate.Value
                            : defaultStartDate;

                        viewModel.DateLeft ??= defaultStartDate;
                        viewModel.DateArrived ??= defaultEndDate;
                    }
                }
            }

            viewModel = await PopulateSelectListsAsync(viewModel, cancellationToken);
            if (viewModel.CustomerOrderSlipId.HasValue)
            {
                List<int>? assigned = await GetAssignedTugboatsAsync(viewModel.CustomerOrderSlipId.Value, cancellationToken);
                if (assigned != null)
                {
                    viewModel.Tugboats = viewModel.Tugboats?.Where(t => int.TryParse(t.Value, out int id) && assigned.Contains(id)).ToList();
                }
            }

            return viewModel;
        }

        private async Task<List<int>?> GetAssignedTugboatsAsync(int customerOrderSlipId, CancellationToken ct)
        {
            var schedule = await unitOfWork.VesselSchedule.GetAsync(s => s.CustomerOrderSlipId == customerOrderSlipId, ct);
            return schedule == null ? null : JsonSerializer.Deserialize<List<int>>(schedule.AssignedTugboatIds ?? "[]") ?? [];
        }

        public async Task<ServiceResult<int>> CreateDispatchTicketAsync(DispatchTicketViewModel viewModel, IFormFile? imageFile, IFormFile? videoFile, string username, CancellationToken cancellationToken, bool canEditWateringRate = true)
        {
            DispatchTicket? created = null;
            try
            {
                if (!viewModel.CustomerOrderSlipId.HasValue)
                {
                    return ServiceResult<int>.Failure("Dispatch tickets must be created under a COS.");
                }

                if (imageFile is { Length: > 0 } && !await IsSupportedImageAsync(imageFile, cancellationToken))
                {
                    return ServiceResult<int>.Failure("Upload a valid JPEG, PNG, GIF, or WebP image of up to 10 MB.");
                }

                if (videoFile is { Length: > 0 } && !await IsSupportedVideoAsync(videoFile, cancellationToken))
                {
                    return ServiceResult<int>.Failure("Upload a valid MP4, MOV, WebM, AVI, or MKV video of up to 50 MB.");
                }

                var readinessError = await ValidateReadyAsync(viewModel, cancellationToken, canEditWateringRate);
                if (readinessError != null)
                {
                    return ServiceResult<int>.Failure(readinessError);
                }

                if (!await IsCustomerOrderSlipEditableAsync(viewModel.CustomerOrderSlipId, cancellationToken))
                {
                    return ServiceResult<int>.Failure("Cannot add ticket — parent COS is cancelled or closed.");
                }

                if (viewModel.CustomerOrderSlipId.HasValue && await unitOfWork.DispatchTicket.GetAsync(dt => dt.CustomerOrderSlipId == viewModel.CustomerOrderSlipId && dt.Status == MsapConstants.DispatchTicketStatus.Billed, cancellationToken) != null)
                {
                    return ServiceResult<int>.Failure("Cannot add ticket — COS already has billed tickets.");
                }

                List<int>? assignedTugs = await GetAssignedTugboatsAsync(viewModel.CustomerOrderSlipId.Value, cancellationToken);
                if (assignedTugs != null && !assignedTugs.Contains(viewModel.TugBoatId))
                {
                    return ServiceResult<int>.Failure("Choose a tugboat assigned to this vessel schedule.");
                }

                var scheduled = await unitOfWork.VesselSchedule.GetAsync(s => s.CustomerOrderSlipId == viewModel.CustomerOrderSlipId, cancellationToken);
                if (scheduled != null)
                {
                    scheduled = await unitOfWork.VesselSchedule.GetScheduleWithDetailsAsync(scheduled.VesselScheduleId, cancellationToken);
                    if (scheduled != null && scheduled.ApprovedRevision.HasValue && (scheduled.ApprovedRevision != scheduled.Revision || scheduled.Status == MsapConstants.VesselScheduleStatus.Tentative))
                    {
                        return ServiceResult<int>.Failure("This vessel schedule was revised and requires commercial re-approval before ticket recording.");
                    }
                }
                if (scheduled?.ServiceEntries.Count > 0 || viewModel.VesselScheduleServiceEntryId.HasValue)
                {
                    var expected = scheduled?.ServiceEntries.SingleOrDefault(e => e.VesselScheduleServiceEntryId == viewModel.VesselScheduleServiceEntryId);
                    if (expected == null || expected.CancelledAt.HasValue || expected.TugboatId != viewModel.TugBoatId || expected.ServiceId != viewModel.ServiceId)
                    {
                        return ServiceResult<int>.Failure("Choose an expected service from this COS before recording its ticket.");
                    }
                    var actualError = await ValidateExpectedActualAsync(viewModel, cancellationToken, canEditWateringRate: canEditWateringRate);
                    if (actualError != null)
                    {
                        return ServiceResult<int>.Failure(actualError);
                    }
                }

                var model = viewModel.ToEntity();
                if (!canEditWateringRate && await IsWateringServiceAsync(model.ServiceId, cancellationToken))
                {
                    model.DispatchRate = 0m;
                }
                created = model;

                model.CreatedBy = username;
                model.CreatedDate = DateTimeHelper.GetCurrentPhilippineTime();

                // Logic from Repository.AddAsync
                if (model.CustomerOrderSlipId.HasValue)
                {
                    var customerOrderSlip = await unitOfWork.CustomerOrderSlip.GetCustomerOrderSlipWithDetailsAsync(model.CustomerOrderSlipId.Value, cancellationToken);
                    if (customerOrderSlip != null)
                    {
                        model.CustomerId = customerOrderSlip.CustomerId;
                        model.VesselId = customerOrderSlip.VesselId;
                        model.PortId = customerOrderSlip.PortId;
                        model.TerminalId = customerOrderSlip.TerminalId;
                        model.VoyageNumber = customerOrderSlip.VoyageNumber;
                        model.COSNumber = customerOrderSlip.CustomerOrderSlipNumber;
                        model.Date = model.VesselScheduleServiceEntryId.HasValue ? viewModel.Date : customerOrderSlip.Date;
                    }
                }

                var guard = await GuardClosedPeriodAsync(model.Date, cancellationToken);
                if (guard != null)
                {
                    return ServiceResult<int>.Failure(guard.Message!);
                }

                if (model is { DateLeft: not null, DateArrived: not null, TimeLeft: not null, TimeArrived: not null })
                {
                    var start = model.DateLeft.Value.ToDateTime(model.TimeLeft.Value);
                    var end = model.DateArrived.Value.ToDateTime(model.TimeArrived.Value);

                    if (end <= start)
                    {
                        return ServiceResult<int>.Failure("Arrival Date/Time must be strictly after Departure Date/Time.");
                    }

                    model.Status = MsapConstants.DispatchTicketStatus.ForTariff;
                    var duration = (decimal)(end - start).TotalHours;
                    model.TotalHours = Math.Round(Math.Max(duration, 1m), 2);
                }
                else
                {
                    model.Status = MsapConstants.DispatchTicketStatus.ForTariff;
                }

                await unitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    if (scheduled != null)
                    {
                        await unitOfWork.VesselSchedule.GetForUpdateAsync(scheduled.VesselScheduleId, cancellationToken);
                    }
                    var parent = await unitOfWork.CustomerOrderSlip.GetForUpdateAsync(model.CustomerOrderSlipId!.Value, cancellationToken);
                    var booking = await unitOfWork.VesselSchedule.GetAsync(s => s.CustomerOrderSlipId == model.CustomerOrderSlipId, cancellationToken);
                    if (parent?.Status != MsapConstants.CustomerOrderSlipStatus.Open ||
                        booking?.Status is MsapConstants.VesselScheduleStatus.Completed or MsapConstants.VesselScheduleStatus.Cancelled)
                    {
                        throw new InvalidOperationException("Cannot add a ticket to a closed, cancelled or operationally completed booking.");
                    }
                    if (booking != null)
                    {
                        booking = await unitOfWork.VesselSchedule.GetScheduleWithDetailsAsync(booking.VesselScheduleId, cancellationToken);
                    }
                    if (booking?.ServiceEntries.Count > 0 || model.VesselScheduleServiceEntryId.HasValue)
                    {
                        var expected = booking?.ServiceEntries.SingleOrDefault(e => e.VesselScheduleServiceEntryId == model.VesselScheduleServiceEntryId);
                        if (expected == null || expected.CancelledAt.HasValue || expected.TugboatId != model.TugBoatId || expected.ServiceId != model.ServiceId)
                        {
                            throw new InvalidOperationException("The expected service changed. Reload the COS before recording its ticket.");
                        }
                        if (await unitOfWork.DispatchTicket.GetAsync(t => t.VesselScheduleServiceEntryId == model.VesselScheduleServiceEntryId && t.Status != MsapConstants.DispatchTicketStatus.Deleted, cancellationToken) != null)
                        {
                            throw new InvalidOperationException("A ticket has already been recorded for this expected service.");
                        }
                    }
                    List<int>? currentTugs = await GetAssignedTugboatsAsync(model.CustomerOrderSlipId.Value, cancellationToken);
                    if (currentTugs != null && !currentTugs.Contains(model.TugBoatId))
                    {
                        throw new InvalidOperationException("Choose a tugboat assigned to this vessel schedule.");
                    }
                    readinessError = await ValidateReadyAsync(viewModel, cancellationToken, canEditWateringRate);
                    if (readinessError != null)
                    {
                        throw new InvalidOperationException(readinessError);
                    }
                    model.CustomerId = parent.CustomerId;
                    model.VesselId = parent.VesselId;
                    model.PortId = parent.PortId;
                    model.TerminalId = parent.TerminalId;
                    model.VoyageNumber = parent.VoyageNumber;
                    model.COSNumber = parent.CustomerOrderSlipNumber;
                    model.Date = model.VesselScheduleServiceEntryId.HasValue ? viewModel.Date : parent.Date;
                    if (model.VesselScheduleServiceEntryId.HasValue)
                    {
                        var duration = model.DateArrived!.Value.ToDateTime(model.TimeArrived!.Value)
                            - model.DateLeft!.Value.ToDateTime(model.TimeLeft!.Value);
                        model.RawDurationMinutes = (int)duration.TotalMinutes;
                        model.RawDurationHours = (decimal)duration.TotalHours;
                    }
                    string? chargeBlocker = null;
                    if (booking != null && model.VesselScheduleServiceEntryId.HasValue)
                    {
                        chargeBlocker = await ScheduledTicketCharges.ApplyAsync(unitOfWork, model, booking, username, cancellationToken);
                    }
                    if (imageFile is { Length: > 0 })
                    {
                        var ext = Path.GetExtension(imageFile.FileName);
                        var name = Path.GetFileNameWithoutExtension(imageFile.FileName);
                        model.ImageName = $"{name}-img-{Guid.NewGuid():N}{ext}";
                        model.ImageSavedUrl = await cloudStorageService.UploadFileAsync(imageFile, model.ImageName);
                    }

                    if (videoFile is { Length: > 0 })
                    {
                        var ext = Path.GetExtension(videoFile.FileName);
                        var name = Path.GetFileNameWithoutExtension(videoFile.FileName);
                        model.VideoName = $"{name}-vid-{Guid.NewGuid():N}{ext}";
                        model.VideoSavedUrl = await cloudStorageService.UploadFileAsync(videoFile, model.VideoName);
                    }


                    await unitOfWork.DispatchTicket.AddAsync(model, cancellationToken);
                    await unitOfWork.SaveAsync(cancellationToken);
                    await RefreshSbmaAsync(model, cancellationToken);
                    await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username, $"Create dispatch ticket #{model.DispatchNumber}{(chargeBlocker == null ? "" : $"; {chargeBlocker}")}", "Dispatch Ticket", model.DispatchTicketId, model.DispatchNumber), cancellationToken);
                    await unitOfWork.SaveAsync(cancellationToken);
                }, cancellationToken);

                return ServiceResult<int>.Success(model.DispatchTicketId, $"Dispatch Ticket #{model.DispatchNumber} was successfully created.");
            }
            catch (Exception ex)
            {
                await DeleteFilesAsync([created?.ImageName, created?.VideoName]);
                logger.LogError(ex, "Failed to create dispatch ticket");
                return ServiceResult<int>.Failure($"Failed to create dispatch ticket: {ExceptionHelper.GetErrorMessage(ex)}");
            }
        }

        public async Task<ServiceResult<TicketChargeReviewViewModel>> PreviewChargesAsync(int id, int customerOrderSlipId, CancellationToken ct)
        {
            var ticket = await unitOfWork.DispatchTicket.GetAsync(t => t.DispatchTicketId == id && t.CustomerOrderSlipId == customerOrderSlipId, ct);
            var booking = await unitOfWork.VesselSchedule.GetAsync(s => s.CustomerOrderSlipId == customerOrderSlipId, ct);
            var schedule = booking == null ? null : await unitOfWork.VesselSchedule.GetScheduleWithDetailsAsync(booking.VesselScheduleId, ct);
            if (ticket?.VesselScheduleServiceEntryId == null || schedule == null
                || !schedule.ServiceEntries.Any(e => e.VesselScheduleServiceEntryId == ticket.VesselScheduleServiceEntryId))
            {
                return ServiceResult<TicketChargeReviewViewModel>.Failure("The scheduled ticket is unavailable.");
            }
            var preview = await ScheduledTicketCharges.PreviewAsync(unitOfWork, ticket, schedule, ct);
            var entry = schedule.ServiceEntries.Single(e => e.VesselScheduleServiceEntryId == ticket.VesselScheduleServiceEntryId);
            string? blocker = ScheduledTicketCharges.GetBlocker(preview.Ticket, schedule, entry, preview.Tariff, preview.Baf);
            if (blocker != null)
            {
                return ServiceResult<TicketChargeReviewViewModel>.Failure(blocker);
            }
            return ServiceResult<TicketChargeReviewViewModel>.Success(new TicketChargeReviewViewModel
            {
                DispatchTicketId = id, CustomerOrderSlipId = customerOrderSlipId, TicketNumber = ticket.DispatchNumber,
                HasSavedCharges = ticket.Status is MsapConstants.DispatchTicketStatus.ForBilling or MsapConstants.DispatchTicketStatus.Billed,
                SavedBafRate = ticket.BAFRate, ProposedBafRate = preview.Ticket.BAFRate,
                SavedTariffRate = ticket.DispatchRate, ProposedTariffRate = preview.Ticket.DispatchRate,
                SavedGross = ticket.TotalBilling, ProposedGross = preview.Ticket.TotalBilling,
                SavedNet = ticket.TotalNetRevenue, ProposedNet = preview.Ticket.TotalNetRevenue,
                Fingerprint = ScheduledTicketCharges.ReviewFingerprint(ticket, preview.Ticket, schedule)
            });
        }

        public async Task<ServiceResult> RecalculateChargesAsync(int id, int customerOrderSlipId, string username, CancellationToken ct, string? reviewedFingerprint = null)
        {
            try
            {
                var schedule = await unitOfWork.VesselSchedule.GetAsync(s => s.CustomerOrderSlipId == customerOrderSlipId, ct);
                if (schedule == null)
                {
                    return ServiceResult.Failure("The ticket must belong to an approved vessel schedule.");
                }
                var scheduleId = schedule.VesselScheduleId;
                var result = ServiceResult.Failure("The approved COS is unavailable.");
                await unitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    schedule = await unitOfWork.VesselSchedule.GetForUpdateAsync(scheduleId, ct);
                    var job = await unitOfWork.CustomerOrderSlip.GetForUpdateAsync(customerOrderSlipId, ct);
                    if (job?.Status != MsapConstants.CustomerOrderSlipStatus.Open || schedule == null
                        || schedule.ApprovedRevision != schedule.Revision
                        || schedule.Status is not (MsapConstants.VesselScheduleStatus.Confirmed or MsapConstants.VesselScheduleStatus.InProgress or MsapConstants.VesselScheduleStatus.Completed))
                    {
                        result = ServiceResult.Failure("Approve the current COS revision before recalculating charges.");
                        return;
                    }
                    var ticket = await unitOfWork.DispatchTicket.GetAsync(t => t.DispatchTicketId == id && t.CustomerOrderSlipId == customerOrderSlipId, ct);
                    if (ticket == null || !ticket.VesselScheduleServiceEntryId.HasValue)
                    {
                        result = ServiceResult.Failure("The expected service ticket was not found in this COS.");
                        return;
                    }
                    if (ticket.Status is not (MsapConstants.DispatchTicketStatus.AwaitingRate or MsapConstants.DispatchTicketStatus.ForTariff or MsapConstants.DispatchTicketStatus.ForBilling
                            or MsapConstants.DispatchTicketStatus.ForApproval or MsapConstants.DispatchTicketStatus.Disapproved)
                        || await unitOfWork.Billing.GetAsync(b => b.CustomerOrderSlipId == customerOrderSlipId && b.Status != MsapConstants.BillingStatus.ForPosting, ct) != null
                        || await unitOfWork.DispatchTicket.GetAsync(t => t.CustomerOrderSlipId == customerOrderSlipId
                            && t.Status == MsapConstants.DispatchTicketStatus.Billed, ct) != null)
                    {
                        result = ServiceResult.Failure("Only unbilled tickets without approved billing can be recalculated.");
                        return;
                    }
                    var isAuthorizedRevision = ticket.PeriodStatus is MsapPeriodStatus.Final or MsapPeriodStatus.Adjusted || ticket.BillingId.HasValue;
                    if (!isAuthorizedRevision)
                    {
                        var periodBlocker = await GuardClosedPeriodAsync(ticket.Date, ct);
                        if (periodBlocker == null && ticket.DateLeft.HasValue)
                        {
                            periodBlocker = await GuardClosedPeriodAsync(ticket.DateLeft.Value, ct);
                        }
                        if (periodBlocker != null)
                        {
                            result = periodBlocker;
                            return;
                        }
                    }
                    schedule = await unitOfWork.VesselSchedule.GetScheduleWithDetailsAsync(schedule.VesselScheduleId, ct);
                    var entry = schedule?.ServiceEntries.SingleOrDefault(e => e.VesselScheduleServiceEntryId == ticket.VesselScheduleServiceEntryId);
                    if (schedule == null || entry == null || entry.TugboatId != ticket.TugBoatId || entry.ServiceId != ticket.ServiceId)
                    {
                        result = ServiceResult.Failure("The ticket does not match its approved service requirement.");
                        return;
                    }
                    var preview = await ScheduledTicketCharges.PreviewAsync(unitOfWork, ticket, schedule, ct);
                    if (string.IsNullOrEmpty(reviewedFingerprint) || reviewedFingerprint != ScheduledTicketCharges.ReviewFingerprint(ticket, preview.Ticket, schedule))
                    {
                        result = ServiceResult.Failure("Ticket charges or applicable rates changed. Review the comparison again before recalculating.");
                        return;
                    }
                    decimal oldGross = ticket.TotalBilling;
                    decimal oldNet = ticket.TotalNetRevenue;
                    decimal oldBaf = ticket.BAFRate;
                    decimal oldTariff = ticket.DispatchRate;
                    bool oldManualTariff = ticket.IsManualTariffRate;
                    var blocker = ScheduledTicketCharges.Apply(ticket, schedule, entry, preview.Tariff, preview.Baf);
                    if (blocker != null)
                    {
                        throw new InvalidOperationException(blocker);
                    }
                    await RefreshSbmaAsync(ticket, ct);
                    ticket.TariffBy = username;
                    ticket.TariffDate = DateTimeHelper.GetCurrentPhilippineTime();
                    ticket.EditedBy = username;
                    ticket.EditedDate = DateTimeHelper.GetCurrentPhilippineTime();
                    if (ticket.PeriodStatus is MsapPeriodStatus.Final or MsapPeriodStatus.Adjusted)
                    {
                        var fieldDiffs = new List<MsapFieldChange>();
                        if (ticket.PeriodStatus == MsapPeriodStatus.Final)
                        {
                            ticket.PeriodStatus = MsapPeriodStatus.Adjusted;
                            fieldDiffs.Add(new MsapFieldChange { Field = "PeriodStatus", Label = "Period Status", Before = MsapPeriodStatus.Final, After = MsapPeriodStatus.Adjusted });
                        }
                        if (oldTariff != ticket.DispatchRate)
                        {
                            fieldDiffs.Add(new MsapFieldChange { Field = "DispatchRate", Label = "Dispatch Rate", Before = oldTariff.ToString("N2"), After = ticket.DispatchRate.ToString("N2") });
                        }
                        if (oldBaf != ticket.BAFRate)
                        {
                            fieldDiffs.Add(new MsapFieldChange { Field = "BAFRate", Label = "BAF Rate", Before = oldBaf.ToString("N2"), After = ticket.BAFRate.ToString("N2") });
                        }
                        if (oldGross != ticket.TotalBilling)
                        {
                            fieldDiffs.Add(new MsapFieldChange { Field = "TotalBilling", Label = "Gross Billing", Before = oldGross.ToString("N2"), After = ticket.TotalBilling.ToString("N2") });
                        }
                        if (oldNet != ticket.TotalNetRevenue)
                        {
                            fieldDiffs.Add(new MsapFieldChange { Field = "TotalNetRevenue", Label = "Net Revenue", Before = oldNet.ToString("N2"), After = ticket.TotalNetRevenue.ToString("N2") });
                        }
                        if (fieldDiffs.Count > 0)
                        {
                            await unitOfWork.MsapAdjustmentLog.AddAsync(new MsapAdjustmentLog
                            {
                                DocumentType = "DispatchTicket",
                                RecordId = ticket.DispatchTicketId,
                                ReferenceNumber = ticket.DispatchNumber,
                                Reason = "Charges recalculated from revised schedule terms and service-date rates",
                                ChangesJson = System.Text.Json.JsonSerializer.Serialize(fieldDiffs),
                                EditedBy = username,
                                EditedDate = ticket.EditedDate.Value
                            }, ct);
                        }
                    }
                    if (ticket.BillingId.HasValue)
                    {
                        await SyncDraftBillingAmountsAsync(ticket.BillingId.Value, ct);
                    }
                    await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username, $"Recalculate charges for #{ticket.DispatchNumber}: tariff {oldTariff} -> {ticket.DispatchRate} (manual {oldManualTariff} -> {ticket.IsManualTariffRate}); BAF {oldBaf} -> {ticket.BAFRate}; gross {oldGross} -> {ticket.TotalBilling}; net {oldNet} -> {ticket.TotalNetRevenue}. {blocker ?? "Charges calculated from approved COS terms and service-date rates"}", "Dispatch Ticket", ticket.DispatchTicketId, ticket.DispatchNumber), ct);
                    await unitOfWork.SaveAsync(ct);
                    result = blocker == null ? ServiceResult.Success("Ticket charges recalculated successfully.") : ServiceResult.Failure(blocker);
                }, ct);
                return result;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to recalculate ticket {Id}", id);
                return ServiceResult.Failure("Unable to recalculate charges. Refresh the COS and try again.");
            }
        }

        public async Task<ServiceResult> UpdateDispatchTicketAsync(DispatchTicketViewModel viewModel, IFormFile? imageFile, IFormFile? videoFile, string username, CancellationToken cancellationToken, bool canEditWateringRate = true)
        {
            DispatchTicket? ticket = null;
            string? originalImage = null;
            string? originalVideo = null;
            bool committed = false;
            try
            {
                if (imageFile is { Length: > 0 } && !await IsSupportedImageAsync(imageFile, cancellationToken))
                {
                    return ServiceResult.Failure("Upload a valid JPEG, PNG, GIF, or WebP image of up to 10 MB.");
                }

                if (videoFile is { Length: > 0 } && !await IsSupportedVideoAsync(videoFile, cancellationToken))
                {
                    return ServiceResult.Failure("Upload a valid MP4, MOV, WebM, AVI, or MKV video of up to 50 MB.");
                }

                ticket = await unitOfWork.DispatchTicket.GetAsync(t => t.DispatchTicketId == viewModel.DispatchTicketId, cancellationToken);
                originalImage = ticket?.ImageName;
                originalVideo = ticket?.VideoName;
                if (ticket?.VesselScheduleServiceEntryId == null)
                {
                    return ServiceResult.Failure("Link this ticket to an approved COS service before editing.");
                }
                if (viewModel.VesselScheduleServiceEntryId != ticket.VesselScheduleServiceEntryId)
                {
                    return ServiceResult.Failure("The ticket must retain its original COS service link.");
                }
                var result = ServiceResult.Failure("An open COS and active schedule are required before editing this ticket.");
                await unitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    var schedule = await unitOfWork.VesselSchedule.GetAsync(s => s.CustomerOrderSlipId == ticket.CustomerOrderSlipId, cancellationToken);
                    if (schedule == null)
                    {
                        return;
                    }
                    schedule = await unitOfWork.VesselSchedule.GetForUpdateAsync(schedule.VesselScheduleId, cancellationToken);
                    var job = await unitOfWork.CustomerOrderSlip.GetForUpdateAsync(ticket.CustomerOrderSlipId!.Value, cancellationToken);
                    if (job?.Status != MsapConstants.CustomerOrderSlipStatus.Open || schedule == null
                        || schedule.Status is not (MsapConstants.VesselScheduleStatus.Tentative or MsapConstants.VesselScheduleStatus.Confirmed or MsapConstants.VesselScheduleStatus.InProgress or MsapConstants.VesselScheduleStatus.Completed))
                    {
                        return;
                    }
                    result = await UpdateDispatchTicketCoreAsync(viewModel, imageFile, videoFile, username, cancellationToken, canEditWateringRate);
                    if (!result.IsSuccess)
                    {
                        throw new InvalidOperationException(result.Message);
                    }
                }, cancellationToken);
                committed = result.IsSuccess;
                return result;
            }
            catch (InvalidOperationException ex)
            {
                return ServiceResult.Failure(ex.Message);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to update expected service ticket {Id}", viewModel.DispatchTicketId);
                return ServiceResult.Failure("Failed to update the ticket. Refresh the COS and try again.");
            }
            finally
            {
                if (ticket != null)
                {
                    await DeleteFilesAsync([
                        ticket.ImageName != originalImage ? committed ? originalImage : ticket.ImageName : null,
                        ticket.VideoName != originalVideo ? committed ? originalVideo : ticket.VideoName : null
                    ]);
                }
            }
        }

        private async Task<ServiceResult> UpdateDispatchTicketCoreAsync(DispatchTicketViewModel viewModel, IFormFile? imageFile, IFormFile? videoFile, string username, CancellationToken cancellationToken, bool canEditWateringRate = true)
        {
            try
            {
                var readinessError = await ValidateReadyAsync(viewModel, cancellationToken, canEditWateringRate);
                if (readinessError != null)
                {
                    return ServiceResult.Failure(readinessError);
                }
                if (!await IsTicketCustomerOrderSlipEditableAsync(viewModel.DispatchTicketId!.Value, cancellationToken))
                {
                    return ServiceResult.Failure("Cannot edit ticket — parent COS is cancelled or closed.");
                }

                var currentModel = await unitOfWork.DispatchTicket.GetAsync(dt => dt.DispatchTicketId == viewModel.DispatchTicketId, cancellationToken);
                if (currentModel == null)
                {
                    return ServiceResult.Failure("Ticket not found.", ServiceResultStatus.NotFound);
                }

                var isAuthorizedAdjustment = currentModel.PeriodStatus is MsapPeriodStatus.Final or MsapPeriodStatus.Adjusted || currentModel.BillingId.HasValue;
                if (!isAuthorizedAdjustment)
                {
                    var guard = await GuardClosedPeriodAsync(currentModel.Date, cancellationToken);
                    if (guard != null)
                    {
                        return guard;
                    }
                }

                if (currentModel.CustomerOrderSlipId.HasValue && await unitOfWork.DispatchTicket.GetAsync(dt => dt.CustomerOrderSlipId == currentModel.CustomerOrderSlipId && dt.Status == MsapConstants.DispatchTicketStatus.Billed, cancellationToken) != null)
                {
                    return ServiceResult.Failure("Cannot edit ticket — COS already has billed tickets.");
                }

                if (currentModel.VesselScheduleServiceEntryId.HasValue)
                {
                    if (viewModel.CustomerOrderSlipId != currentModel.CustomerOrderSlipId || viewModel.TugBoatId != currentModel.TugBoatId
                        || viewModel.ServiceId != currentModel.ServiceId || viewModel.CustomerId != currentModel.CustomerId
                        || viewModel.VesselId != currentModel.VesselId || viewModel.PortId != currentModel.PortId
                        || viewModel.TerminalId != currentModel.TerminalId)
                    {
                        return ServiceResult.Failure("The ticket must retain its approved COS, tugboat, service and booking details.");
                    }
                    var actualError = await ValidateExpectedActualAsync(viewModel, cancellationToken, isAuthorizedAdjustment, canEditWateringRate);
                    if (actualError != null)
                    {
                        return ServiceResult.Failure(actualError);
                    }
                }

                var originalTotalHours = currentModel.TotalHours;
                var originalDispatchRate = currentModel.DispatchRate;
                var originalBafRate = currentModel.BAFRate;
                var originalTotalBilling = currentModel.TotalBilling;
                var originalTotalNetRevenue = currentModel.TotalNetRevenue;
                var changes = new List<string>();
                var fieldDiffs = new List<MsapFieldChange>();

                void AddChange(string name, object? oldVal, object? newVal, string? label = null)
                {
                    if (!Equals(oldVal, newVal))
                    {
                        changes.Add($"{name}: '{oldVal}' -> '{newVal}'");
                        fieldDiffs.Add(new MsapFieldChange
                        {
                            Field = name,
                            Label = label ?? name,
                            Before = oldVal?.ToString(),
                            After = newVal?.ToString()
                        });
                    }
                }

                // Date validation and total hours
                if (viewModel is { DateLeft: not null, DateArrived: not null, TimeLeft: not null, TimeArrived: not null })
                {
                    var departure = viewModel.DateLeft.Value.ToDateTime(viewModel.TimeLeft.Value);
                    var arrival = viewModel.DateArrived.Value.ToDateTime(viewModel.TimeArrived.Value);
                    if (arrival <= departure)
                    {
                        return ServiceResult.Failure("Date/Time Left cannot be later than Date/Time Arrived!");
                    }

                    var newTotalHours = Math.Round(Math.Max((decimal)(arrival - departure).TotalHours, 1m), 2);
                    AddChange("TotalHours", originalTotalHours, newTotalHours);
                    currentModel.TotalHours = newTotalHours;
                }

                // Map other fields and track changes
                AddChange(nameof(viewModel.Date), currentModel.Date, viewModel.Date);
                AddChange(nameof(viewModel.DispatchNumber), currentModel.DispatchNumber, viewModel.DispatchNumber);
                AddChange(nameof(viewModel.COSNumber), currentModel.COSNumber, viewModel.COSNumber);
                AddChange(nameof(viewModel.VoyageNumber), currentModel.VoyageNumber, viewModel.VoyageNumber);
                AddChange(nameof(viewModel.CustomerId), currentModel.CustomerId, viewModel.CustomerId);
                AddChange(nameof(viewModel.DateLeft), currentModel.DateLeft, viewModel.DateLeft);
                AddChange(nameof(viewModel.TimeLeft), currentModel.TimeLeft, viewModel.TimeLeft);
                AddChange(nameof(viewModel.DateArrived), currentModel.DateArrived, viewModel.DateArrived);
                AddChange(nameof(viewModel.TimeArrived), currentModel.TimeArrived, viewModel.TimeArrived);
                AddChange(nameof(viewModel.TerminalId), currentModel.TerminalId, viewModel.TerminalId);
                AddChange(nameof(viewModel.PortId), currentModel.PortId, viewModel.PortId);
                AddChange(nameof(viewModel.ServiceId), currentModel.ServiceId, viewModel.ServiceId);
                AddChange(nameof(viewModel.TugBoatId), currentModel.TugBoatId, viewModel.TugBoatId);
                AddChange(nameof(viewModel.TugMasterId), currentModel.TugMasterId, viewModel.TugMasterId);
                AddChange(nameof(viewModel.VesselId), currentModel.VesselId, viewModel.VesselId);
                AddChange(nameof(viewModel.Remarks), currentModel.Remarks, viewModel.Remarks);
                var isWatering = MsapConstants.IsWateringService(currentModel.Service?.ServiceNumber)
                    || await IsWateringServiceAsync(currentModel.ServiceId, cancellationToken);
                if (isWatering)
                {
                    AddChange(nameof(viewModel.Tons), currentModel.Tons, viewModel.Tons, "Tons");
                    if (canEditWateringRate)
                    {
                        AddChange(nameof(viewModel.DispatchRate), currentModel.DispatchRate, viewModel.DispatchRate ?? 0m, "Rate");
                    }
                }

                currentModel.Date = viewModel.Date;
                currentModel.DispatchNumber = viewModel.DispatchNumber;
                currentModel.COSNumber = viewModel.COSNumber;
                currentModel.VoyageNumber = viewModel.VoyageNumber;
                currentModel.CustomerId = viewModel.CustomerId;
                currentModel.DateLeft = viewModel.DateLeft;
                currentModel.TimeLeft = viewModel.TimeLeft;
                currentModel.DateArrived = viewModel.DateArrived;
                currentModel.TimeArrived = viewModel.TimeArrived;
                currentModel.TerminalId = viewModel.TerminalId;
                currentModel.PortId = viewModel.PortId;
                currentModel.ServiceId = viewModel.ServiceId;
                currentModel.TugBoatId = viewModel.TugBoatId;
                currentModel.TugMasterId = viewModel.TugMasterId;
                currentModel.VesselId = viewModel.VesselId;
                currentModel.Remarks = viewModel.Remarks;
                currentModel.Tons = viewModel.Tons;
                if (isWatering && canEditWateringRate)
                {
                    currentModel.DispatchRate = viewModel.DispatchRate ?? 0m;
                }
                currentModel.CustomerOrderSlipId = viewModel.CustomerOrderSlipId;
                currentModel.EditedBy = username;
                currentModel.EditedDate = DateTimeHelper.GetCurrentPhilippineTime();

                if (currentModel.VesselScheduleServiceEntryId.HasValue)
                {
                    var duration = currentModel.DateArrived!.Value.ToDateTime(currentModel.TimeArrived!.Value)
                        - currentModel.DateLeft!.Value.ToDateTime(currentModel.TimeLeft!.Value);
                    currentModel.RawDurationMinutes = (int)duration.TotalMinutes;
                    currentModel.RawDurationHours = (decimal)duration.TotalHours;
                    currentModel.COSNumber = (await unitOfWork.CustomerOrderSlip.GetAsync(j => j.CustomerOrderSlipId == currentModel.CustomerOrderSlipId, cancellationToken))!.CustomerOrderSlipNumber;
                    currentModel.Date = viewModel.Date;
                }

                // Smart Reset Logic: Only reset tariff if critical fields changed
                var criticalFieldsChanged = changes.Any(c =>
                    c.StartsWith("ServiceId:") ||
                    c.StartsWith("TugBoatId:") ||
                    c.StartsWith("DateLeft:") ||
                    c.StartsWith("TimeLeft:") ||
                    c.StartsWith("DateArrived:") ||
                    c.StartsWith("TimeArrived:") ||
                    c.StartsWith("TotalHours:") ||
                    c.StartsWith("Tons:") ||
                    c.StartsWith("DispatchRate:"));

                if (criticalFieldsChanged && !currentModel.VesselScheduleServiceEntryId.HasValue)
                {
                    currentModel.Status = MsapConstants.DispatchTicketStatus.ForTariff;
                    currentModel.DispatchRate = 0;
                    currentModel.DispatchBillingAmount = 0;
                    currentModel.DispatchDiscount = 0;
                    currentModel.DispatchNetRevenue = 0;
                    currentModel.BAFRate = 0;
                    currentModel.BAFBillingAmount = 0;
                    currentModel.BAFDiscount = 0;
                    currentModel.BAFNetRevenue = 0;
                    currentModel.TotalBilling = 0;
                    currentModel.TotalNetRevenue = 0;
                    currentModel.ApOtherTugs = 0;
                    currentModel.ApOtherTugsIncludesVat = true;
                    currentModel.TariffBy = string.Empty;
                    currentModel.TariffDate = default;
                    currentModel.TariffEditedBy = string.Empty;
                    currentModel.TariffEditedDate = null;
                    changes.Add("Tariff data reset due to critical field change");
                }

                if (criticalFieldsChanged && currentModel.VesselScheduleServiceEntryId.HasValue)
                {
                    var schedule = await unitOfWork.VesselSchedule.GetAsync(s => s.CustomerOrderSlipId == currentModel.CustomerOrderSlipId, cancellationToken);
                    if (schedule == null)
                    {
                        return ServiceResult.Failure("The approved schedule is unavailable.");
                    }
                    schedule = await unitOfWork.VesselSchedule.GetScheduleWithDetailsAsync(schedule.VesselScheduleId, cancellationToken);
                    if (schedule == null)
                    {
                        return ServiceResult.Failure("The linked schedule is unavailable.");
                    }
                    var chargeBlocker = await ScheduledTicketCharges.ApplyAsync(unitOfWork, currentModel, schedule, username, cancellationToken);
                    changes.Add(chargeBlocker == null
                        ? "Charges recalculated from approved schedule terms and service-date rates"
                        : $"Awaiting rate: {chargeBlocker}");
                }

                await RefreshSbmaAsync(currentModel, cancellationToken);
                // File management
                if (imageFile is { Length: > 0 })
                {
                    var ext = Path.GetExtension(imageFile.FileName).ToLowerInvariant();
                    var name = Path.GetFileNameWithoutExtension(imageFile.FileName);
                    currentModel.ImageName = $"{name}-img-{Guid.NewGuid():N}{ext}";
                    currentModel.ImageSavedUrl = await cloudStorageService.UploadFileAsync(imageFile, currentModel.ImageName);
                    changes.Add("Image updated");
                }

                if (videoFile is { Length: > 0 })
                {
                    var ext = Path.GetExtension(videoFile.FileName).ToLowerInvariant();
                    var name = Path.GetFileNameWithoutExtension(videoFile.FileName);
                    currentModel.VideoName = $"{name}-vid-{Guid.NewGuid():N}{ext}";
                    currentModel.VideoSavedUrl = await cloudStorageService.UploadFileAsync(videoFile, currentModel.VideoName);
                    changes.Add("Video updated");
                }

                if (currentModel.PeriodStatus is MsapPeriodStatus.Final or MsapPeriodStatus.Adjusted && changes.Count > 0)
                {
                    if (currentModel.PeriodStatus == MsapPeriodStatus.Final)
                    {
                        currentModel.PeriodStatus = MsapPeriodStatus.Adjusted;
                        fieldDiffs.Insert(0, new MsapFieldChange { Field = "PeriodStatus", Label = "Period Status", Before = MsapPeriodStatus.Final, After = MsapPeriodStatus.Adjusted });
                    }
                    if (originalDispatchRate != currentModel.DispatchRate)
                    {
                        fieldDiffs.Add(new MsapFieldChange { Field = "DispatchRate", Label = "Dispatch Rate", Before = originalDispatchRate.ToString("N2"), After = currentModel.DispatchRate.ToString("N2") });
                    }
                    if (originalBafRate != currentModel.BAFRate)
                    {
                        fieldDiffs.Add(new MsapFieldChange { Field = "BAFRate", Label = "BAF Rate", Before = originalBafRate.ToString("N2"), After = currentModel.BAFRate.ToString("N2") });
                    }
                    if (originalTotalBilling != currentModel.TotalBilling)
                    {
                        fieldDiffs.Add(new MsapFieldChange { Field = "TotalBilling", Label = "Gross Billing", Before = originalTotalBilling.ToString("N2"), After = currentModel.TotalBilling.ToString("N2") });
                    }
                    if (originalTotalNetRevenue != currentModel.TotalNetRevenue)
                    {
                        fieldDiffs.Add(new MsapFieldChange { Field = "TotalNetRevenue", Label = "Net Revenue", Before = originalTotalNetRevenue.ToString("N2"), After = currentModel.TotalNetRevenue.ToString("N2") });
                    }
                    await unitOfWork.MsapAdjustmentLog.AddAsync(new MsapAdjustmentLog
                    {
                        DocumentType = "DispatchTicket",
                        RecordId = currentModel.DispatchTicketId,
                        ReferenceNumber = currentModel.DispatchNumber,
                        Reason = "Ticket details edited after period finalization",
                        ChangesJson = System.Text.Json.JsonSerializer.Serialize(fieldDiffs),
                        EditedBy = username,
                        EditedDate = currentModel.EditedDate ?? DateTimeHelper.GetCurrentPhilippineTime()
                    }, cancellationToken);
                }

                if (currentModel.BillingId.HasValue)
                {
                    await SyncDraftBillingAmountsAsync(currentModel.BillingId.Value, cancellationToken);
                }

                var auditMessage = changes.Any()
                    ? $"Edit dispatch ticket #{currentModel.DispatchNumber}, {string.Join(", ", changes)}"
                    : $"No changes detected for #{currentModel.DispatchNumber}";

                await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username, auditMessage, "Dispatch Ticket", currentModel.DispatchTicketId, currentModel.DispatchNumber), cancellationToken);
                await unitOfWork.SaveAsync(cancellationToken);

                return ServiceResult.Success("Entry edited successfully!");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to edit ticket");
                return ServiceResult.Failure($"Failed to edit ticket: {ExceptionHelper.GetErrorMessage(ex)}");
            }
        }

        public async Task<ServiceResult> DeleteTicketAsync(int id, string username, CancellationToken cancellationToken)
        {
            try
            {
                if (!await IsTicketCustomerOrderSlipEditableAsync(id, cancellationToken))
                {
                    return ServiceResult.Failure("Cannot delete ticket — parent COS is closed or cancelled.");
                }

                var model = await unitOfWork.DispatchTicket.GetAsync(dt => dt.DispatchTicketId == id, cancellationToken);
                if (model == null)
                {
                    return ServiceResult.Failure("Ticket not found.", ServiceResultStatus.NotFound);
                }

                var guard = await GuardClosedPeriodAsync(model.Date, cancellationToken);
                if (guard != null)
                {
                    return guard;
                }

                if (model.VesselScheduleServiceEntryId.HasValue)
                {
                    return ServiceResult.Failure("Required service tickets cannot be deleted. Revise the booking before actual ticket entry, or cancel the COS.");
                }

                if (model.Status != MsapConstants.DispatchTicketStatus.ForTariff &&
                    model.Status != MsapConstants.DispatchTicketStatus.Disapproved)
                {
                    return ServiceResult.Failure($"Cannot delete ticket — status is '{model.Status}' and must be disapproved or have no tariff applied.");
                }

                model.Status = MsapConstants.DispatchTicketStatus.Deleted;
                await RefreshSbmaAsync(model, cancellationToken);
                model.EditedBy = username;
                model.EditedDate = DateTimeHelper.GetCurrentPhilippineTime();

                await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username, $"Deleted dispatch ticket #{model.DispatchNumber}", "Dispatch Ticket", model.DispatchTicketId, model.DispatchNumber), cancellationToken);
                await unitOfWork.SaveAsync(cancellationToken);

                return ServiceResult.Success($"Dispatch Ticket #{model.DispatchNumber} deleted successfully.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to delete ticket");
                return ServiceResult.Failure($"Failed to delete ticket: {ExceptionHelper.GetErrorMessage(ex)}");
            }
        }

        public async Task<ServiceResult> VoidTicketAsync(int id, string reason, string username, CancellationToken cancellationToken, IFormFile? authorizationFile = null)
        {
            string? uploadedAttachment = null;
            var committed = false;
            try
            {
                if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 5)
                {
                    return ServiceResult.Failure("Please provide a valid reason for voiding this ticket (minimum 5 characters).", ServiceResultStatus.ValidationError);
                }

                if (authorizationFile is { Length: > 0 } && !await OtherTugChargeService.IsSupportedDocumentAsync(authorizationFile, cancellationToken))
                {
                    return ServiceResult.Failure("Upload a valid PDF, PNG, or JPEG authorization document of up to 10 MB.", ServiceResultStatus.ValidationError);
                }

                var precheck = await unitOfWork.DispatchTicket.GetAsync(dt => dt.DispatchTicketId == id, cancellationToken);
                var precheckError = await ValidateVoidPreconditionsAsync(precheck, authorizationFile, cancellationToken);
                if (precheckError != null)
                {
                    return precheckError;
                }

                if (authorizationFile is { Length: > 0 })
                {
                    var extension = Path.GetExtension(authorizationFile.FileName).ToLowerInvariant();
                    uploadedAttachment = $"adjustment-auth-{Guid.NewGuid():N}{extension}";
                    await cloudStorageService.UploadFileAsync(authorizationFile, uploadedAttachment);
                }

                var result = ServiceResult.Failure("Failed to void dispatch ticket.");
                await unitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    var current = await unitOfWork.DispatchTicket.GetAsync(dt => dt.DispatchTicketId == id, cancellationToken);
                    if (current == null)
                    {
                        result = ServiceResult.Failure("Ticket not found.", ServiceResultStatus.NotFound);
                        return;
                    }

                    VesselSchedule? schedule = null;
                    CustomerOrderSlip? job = null;
                    if (current.CustomerOrderSlipId.HasValue)
                    {
                        schedule = await unitOfWork.VesselSchedule.GetAsync(s => s.CustomerOrderSlipId == current.CustomerOrderSlipId.Value, cancellationToken);
                        if (schedule != null)
                        {
                            schedule = await unitOfWork.VesselSchedule.GetForUpdateAsync(schedule.VesselScheduleId, cancellationToken);
                        }
                        job = await unitOfWork.CustomerOrderSlip.GetForUpdateAsync(current.CustomerOrderSlipId.Value, cancellationToken);
                    }

                    var model = await unitOfWork.DispatchTicket.GetAsync(dt => dt.DispatchTicketId == id, cancellationToken);
                    var validationError = await ValidateVoidPreconditionsAsync(model, authorizationFile, cancellationToken);
                    if (validationError != null)
                    {
                        result = validationError;
                        return;
                    }

                    var draftBillingId = model!.BillingId;
                    if (draftBillingId.HasValue)
                    {
                        model.BillingId = null;
                        model.Billing = null;
                    }

                    var priorStatus = model.Status;
                    model.Status = MsapConstants.DispatchTicketStatus.Deleted;
                    model.ApOtherTugs = 0m;
                    model.EditedBy = username;
                    model.EditedDate = DateTimeHelper.GetCurrentPhilippineTime();

                    if (model.CustomerOrderSlipId.HasValue)
                    {
                        await RefreshSbmaAsync(model, cancellationToken);

                        if (schedule != null && job != null)
                        {
                            var cosTickets = (await unitOfWork.DispatchTicket.GetAllAsync(t => t.CustomerOrderSlipId == model.CustomerOrderSlipId.Value, cancellationToken)).ToList();
                            var activeTickets = cosTickets.Where(t => t.DispatchTicketId != model.DispatchTicketId && t.Status != MsapConstants.DispatchTicketStatus.Deleted).ToList();
                            var allEntriesResolved = schedule.ServiceEntries.All(e =>
                                e.CancelledAt.HasValue
                                || e.VesselScheduleServiceEntryId == model.VesselScheduleServiceEntryId
                                || cosTickets.Any(t => t.VesselScheduleServiceEntryId == e.VesselScheduleServiceEntryId && t.Status == MsapConstants.DispatchTicketStatus.Deleted));
                            if (activeTickets.Count == 0 && allEntriesResolved)
                            {
                                schedule.Status = MsapConstants.VesselScheduleStatus.Cancelled;
                                schedule.EditedBy = username;
                                schedule.EditedDate = model.EditedDate;
                                job.Status = MsapConstants.CustomerOrderSlipStatus.Cancelled;
                                job.EditedBy = username;
                                job.EditedDate = model.EditedDate;
                            }
                        }
                    }

                    if (draftBillingId.HasValue)
                    {
                        await SyncDraftBillingAmountsAsync(draftBillingId.Value, cancellationToken, username, model.DispatchTicketId);
                    }

                    if (model.PeriodStatus is MsapPeriodStatus.Final or MsapPeriodStatus.Adjusted)
                    {
                        var priorPeriodStatus = model.PeriodStatus;
                        model.PeriodStatus = MsapPeriodStatus.Adjusted;
                        var log = new MsapAdjustmentLog
                        {
                            DocumentType = "DispatchTicket",
                            RecordId = model.DispatchTicketId,
                            ReferenceNumber = model.DispatchNumber,
                            Reason = reason.Trim(),
                            AttachmentUrl = uploadedAttachment,
                            ChangesJson = JsonSerializer.Serialize(new[]
                            {
                                new MsapFieldChange { Field = "PeriodStatus", Label = "Period Status", Before = priorPeriodStatus, After = MsapPeriodStatus.Adjusted },
                                new MsapFieldChange { Field = "Status", Label = "Status", Before = priorStatus, After = MsapConstants.DispatchTicketStatus.Deleted }
                            }),
                            EditedBy = username,
                            EditedDate = DateTimeHelper.GetCurrentPhilippineTime()
                        };
                        await unitOfWork.MsapAdjustmentLog.AddAsync(log, cancellationToken);
                    }

                    await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username, $"Voided dispatch ticket #{model.DispatchNumber}. Reason: {reason.Trim()}", "Dispatch Ticket", model.DispatchTicketId, model.DispatchNumber), cancellationToken);
                    await unitOfWork.SaveAsync(cancellationToken);

                    result = ServiceResult.Success($"Dispatch Ticket #{model.DispatchNumber} voided successfully.");
                }, cancellationToken);

                committed = result.IsSuccess;
                return result;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to void dispatch ticket {Id}", id);
                return ServiceResult.Failure($"Failed to void ticket: {ExceptionHelper.GetErrorMessage(ex)}");
            }
            finally
            {
                if (!committed && uploadedAttachment != null)
                {
                    await DeleteFilesAsync([uploadedAttachment]);
                }
            }
        }

        private async Task<ServiceResult?> ValidateVoidPreconditionsAsync(DispatchTicket? model, IFormFile? authorizationFile, CancellationToken cancellationToken)
        {
            if (model == null)
            {
                return ServiceResult.Failure("Ticket not found.", ServiceResultStatus.NotFound);
            }

            if (model.Status == MsapConstants.DispatchTicketStatus.Deleted)
            {
                return ServiceResult.Failure("This dispatch ticket is already voided.", ServiceResultStatus.ValidationError);
            }

            if (model.PeriodStatus is MsapPeriodStatus.Final or MsapPeriodStatus.Adjusted)
            {
                if (authorizationFile is not { Length: > 0 })
                {
                    return ServiceResult.Failure("An approved authorization document (PDF, PNG, or JPEG) is required to void a finalized-period dispatch ticket.", ServiceResultStatus.ValidationError);
                }
            }
            else
            {
                var guard = await GuardClosedPeriodAsync(model.Date, cancellationToken)
                    ?? (model.DateLeft.HasValue ? await GuardClosedPeriodAsync(model.DateLeft.Value, cancellationToken) : null)
                    ?? (model.DateArrived.HasValue ? await GuardClosedPeriodAsync(model.DateArrived.Value, cancellationToken) : null);
                if (guard != null)
                {
                    return guard;
                }
            }

            if (model.Status == MsapConstants.DispatchTicketStatus.Billed)
            {
                return ServiceResult.Failure("Cannot void a billed ticket. Reopen and revise the billing first.", ServiceResultStatus.ValidationError);
            }

            if (model.BillingId.HasValue)
            {
                var linkedBilling = await unitOfWork.Billing.GetAsync(b => b.MsapBillingId == model.BillingId.Value, cancellationToken);
                if (linkedBilling != null && linkedBilling.Status != MsapConstants.BillingStatus.ForPosting)
                {
                    return ServiceResult.Failure("Cannot void a billed ticket. Reopen and revise the billing first.", ServiceResultStatus.ValidationError);
                }
            }

            if (model.OtherTugChargeLine?.Charge?.ConfirmedAt != null)
            {
                return ServiceResult.Failure("Cannot void ticket: confirmed Other Tug Charge exists. Reopen the provider charge first.", ServiceResultStatus.ValidationError);
            }

            return null;
        }

        public async Task<ServiceResult<DispatchTicketVoidAuthorizationFormViewModel>> BuildVoidAuthorizationFormAsync(
            int id,
            string preparedBy,
            CancellationToken cancellationToken)
        {
            try
            {
                var ticket = await unitOfWork.DispatchTicket.GetDispatchTicketWithDetailsAsync(id, cancellationToken);
                if (ticket == null)
                {
                    return ServiceResult<DispatchTicketVoidAuthorizationFormViewModel>.Failure("Dispatch ticket not found.", ServiceResultStatus.NotFound);
                }

                if (ticket.Status == MsapConstants.DispatchTicketStatus.Deleted)
                {
                    return ServiceResult<DispatchTicketVoidAuthorizationFormViewModel>.Failure("This dispatch ticket is already voided.", ServiceResultStatus.ValidationError);
                }

                CustomerOrderSlip? cos = null;
                VesselSchedule? schedule = null;
                List<DispatchTicket> cosTickets = [];
                if (ticket.CustomerOrderSlipId.HasValue)
                {
                    cos = await unitOfWork.CustomerOrderSlip.GetAsync(c => c.CustomerOrderSlipId == ticket.CustomerOrderSlipId.Value, cancellationToken);
                    schedule = await unitOfWork.VesselSchedule.GetAsync(s => s.CustomerOrderSlipId == ticket.CustomerOrderSlipId.Value, cancellationToken);
                    cosTickets = (await unitOfWork.DispatchTicket.GetAllAsync(t => t.CustomerOrderSlipId == ticket.CustomerOrderSlipId.Value, cancellationToken)).ToList();
                }

                Billing? primaryBill = null;
                Billing? bafBill = null;
                if (ticket.BillingId.HasValue)
                {
                    var linkedBill = await unitOfWork.Billing.GetAsync(b => b.MsapBillingId == ticket.BillingId.Value, cancellationToken);
                    if (linkedBill != null)
                    {
                        primaryBill = linkedBill.BasicBillingId.HasValue
                            ? await unitOfWork.Billing.GetAsync(b => b.MsapBillingId == linkedBill.BasicBillingId.Value, cancellationToken) ?? linkedBill
                            : linkedBill;
                        bafBill = linkedBill.BasicBillingId.HasValue
                            ? linkedBill
                            : primaryBill.BafBilling != null
                                ? await unitOfWork.Billing.GetAsync(b => b.MsapBillingId == primaryBill.BafBilling.MsapBillingId, cancellationToken)
                                : null;
                    }
                }

                var linkedBills = new[] { primaryBill, bafBill }.Where(b => b != null).DistinctBy(b => b!.MsapBillingId).ToList();
                var collectionIds = linkedBills
                    .Where(b => b!.CollectionId.HasValue)
                    .Select(b => b!.CollectionId!.Value)
                    .Distinct()
                    .ToList();
                var linkedCollections = collectionIds.Count > 0
                    ? (await unitOfWork.Collection.GetAllAsync(c => collectionIds.Contains(c.MsapCollectionId) && !c.VoidedDate.HasValue && !c.CanceledDate.HasValue, cancellationToken)).ToList()
                    : [];

                var isSubcon = ticket.Tugboat is { IsCompanyOwned: false, TugboatOwnerId: not null };
                var isFinalized = ticket.PeriodStatus is MsapPeriodStatus.Final or MsapPeriodStatus.Adjusted;
                var periodLabel = ticket.PeriodStatus switch
                {
                    MsapPeriodStatus.Final => "Finalized Period",
                    MsapPeriodStatus.Adjusted => "Adjusted Period",
                    _ => "Open Period"
                };

                var effectiveDate = ticket.DateLeft ?? ticket.Date;
                var accountingPeriodLabel = effectiveDate.ToString("MMM yyyy");

                var serviceWindow = ticket.DateLeft.HasValue && ticket.TimeLeft.HasValue && ticket.DateArrived.HasValue && ticket.TimeArrived.HasValue
                    ? $"{ticket.DateLeft.Value:dd MMM yyyy} {ticket.TimeLeft.Value:HH:mm} – {ticket.DateArrived.Value:dd MMM yyyy} {ticket.TimeArrived.Value:HH:mm}"
                    : ticket.DateLeft.HasValue
                        ? ticket.DateLeft.Value.ToString("dd MMM yyyy")
                        : ticket.Date.ToString("dd MMM yyyy");

                var cosNumber = !string.IsNullOrWhiteSpace(cos?.CustomerOrderSlipNumber)
                    ? cos.CustomerOrderSlipNumber
                    : !string.IsNullOrWhiteSpace(ticket.COSNumber)
                        ? ticket.COSNumber
                        : null;

                var portName = ticket.Terminal?.Port?.PortName;
                var terminalName = ticket.Terminal?.TerminalName;
                var portTerminal = !string.IsNullOrWhiteSpace(portName) && !string.IsNullOrWhiteSpace(terminalName)
                    ? $"{portName} / {terminalName}"
                    : portName ?? terminalName ?? "—";

                var serviceName = ticket.Service != null
                    ? MsapConstants.FormatServiceDisplay(ticket.Service.ServiceNumber, ticket.Service.ServiceName, ticket.Tons)
                    : "—";

                var basicNet = ticket.DispatchNetRevenue;
                var bafNet = ticket.BAFNetRevenue;
                var totalNet = ticket.TotalNetRevenue;
                var sbmaAmount = ticket.SbmaShareAmount;
                var apAmount = ticket.OtherTugChargeLine?.Amount ?? ticket.ApOtherTugs;

                static string FormatNegVariance(decimal amount)
                {
                    return amount == 0m ? "₱0.00" : $"-₱{amount:N2}";
                }

                var varianceRows = new List<DispatchTicketVarianceRow>
                {
                    new()
                    {
                        Label = "Basic Net Revenue",
                        CurrentValue = $"₱{basicNet:N2}",
                        AfterVoidValue = "₱0.00",
                        Variance = FormatNegVariance(basicNet)
                    },
                    new()
                    {
                        Label = "BAF Net Revenue",
                        CurrentValue = $"₱{bafNet:N2}",
                        AfterVoidValue = "₱0.00",
                        Variance = FormatNegVariance(bafNet)
                    },
                    new()
                    {
                        Label = "Total Revenue / Billing Impact",
                        CurrentValue = $"₱{totalNet:N2}",
                        AfterVoidValue = "₱0.00",
                        Variance = FormatNegVariance(totalNet),
                        IsTotal = true
                    }
                };

                if (sbmaAmount > 0m)
                {
                    varianceRows.Add(new DispatchTicketVarianceRow
                    {
                        Label = "SBMA Port Share",
                        CurrentValue = $"₱{sbmaAmount:N2}",
                        AfterVoidValue = "₱0.00",
                        Variance = FormatNegVariance(sbmaAmount)
                    });
                }

                if (apAmount > 0m || ticket.OtherTugChargeLine?.Charge != null)
                {
                    varianceRows.Add(new DispatchTicketVarianceRow
                    {
                        Label = "Other Tug AP / Subcon Cost",
                        CurrentValue = $"₱{apAmount:N2}",
                        AfterVoidValue = "₱0.00",
                        Variance = FormatNegVariance(apAmount)
                    });
                }

                var affectedReports = new List<string>();
                if (isFinalized)
                {
                    affectedReports.Add($"Posted Month Adjustments ({accountingPeriodLabel}) — retroactive void entry");
                }
                if (totalNet > 0m || primaryBill != null || ticket.Status == MsapConstants.DispatchTicketStatus.Billed)
                {
                    affectedReports.Add($"Sales Book & Billing Summary ({FormatNegVariance(totalNet)} revenue variance)");
                }
                var totalCollected = linkedBills.Sum(b => b!.AmountPaid);
                var hasCollection = linkedCollections.Count > 0 || totalCollected > 0m || linkedBills.Any(b => b!.IsPaid);
                if (hasCollection)
                {
                    affectedReports.Add($"Collection & AR Aging Report (₱{totalCollected:N2} collected — receipt reversal required)");
                }
                if (sbmaAmount > 0m)
                {
                    affectedReports.Add($"SBMA Port Share Report ({FormatNegVariance(sbmaAmount)} share variance)");
                }
                if (apAmount > 0m || ticket.OtherTugChargeLine?.Charge?.ConfirmedAt != null)
                {
                    affectedReports.Add($"Other Tug AP / Provider Charges Report ({FormatNegVariance(apAmount)} AP variance)");
                }

                var cascadeRows = new List<DispatchTicketCascadeRow>();
                var unwindSteps = new List<string>();

                // 1. Collection / AR check
                if (hasCollection)
                {
                    var receiptSummary = linkedCollections.Count > 0
                        ? string.Join(", ", linkedCollections.Select(c => $"#{c.MsapCollectionNumber} ({c.PaymentStatus})"))
                        : string.Join(", ", linkedBills.Where(b => !string.IsNullOrWhiteSpace(b!.CollectionNumber)).Select(b => $"#{b!.CollectionNumber}").Distinct());
                    if (string.IsNullOrWhiteSpace(receiptSummary))
                    {
                        receiptSummary = "Recorded Payment";
                    }

                    cascadeRows.Add(new DispatchTicketCascadeRow
                    {
                        Area = "Collection / AR",
                        Reference = receiptSummary,
                        Status = "Action Required",
                        ImpactSummary = $"₱{totalCollected:N2} collected against linked billing. Must void collection receipt(s) before billing can be reopened.",
                        IsBlocker = true
                    });
                    unwindSteps.Add($"Void Collection Receipt {receiptSummary} (releases billing back to For Collection).");
                }
                else
                {
                    cascadeRows.Add(new DispatchTicketCascadeRow
                    {
                        Area = "Collection / AR",
                        Reference = "—",
                        Status = "Clear",
                        ImpactSummary = "No active collection recorded against linked billing.",
                        IsBlocker = false
                    });
                }

                // 2. Billing check
                if (primaryBill != null)
                {
                    var billRef = bafBill != null
                        ? $"#{primaryBill.MsapBillingNumber} / BAF #{bafBill.MsapBillingNumber}"
                        : $"#{primaryBill.MsapBillingNumber}";
                    var combinedBillTotal = linkedBills.Sum(b => b!.Amount);
                    var projectedBillTotal = Math.Max(0m, combinedBillTotal - totalNet);
                    var billingBlocksVoid = ticket.Status == MsapConstants.DispatchTicketStatus.Billed
                        || linkedBills.Any(b => b!.Status != MsapConstants.BillingStatus.ForPosting);

                    if (billingBlocksVoid)
                    {
                        cascadeRows.Add(new DispatchTicketCascadeRow
                        {
                            Area = "Billing",
                            Reference = billRef,
                            Status = primaryBill.Status,
                            ImpactSummary = $"Must reopen billing before voiding ticket. Total billing will drop from ₱{combinedBillTotal:N2} to ₱{projectedBillTotal:N2} ({FormatNegVariance(totalNet)}).",
                            IsBlocker = true
                        });
                        unwindSteps.Add($"Reopen Billing {billRef} to For Posting (voids current Sales Book entry).");
                    }
                    else
                    {
                        cascadeRows.Add(new DispatchTicketCascadeRow
                        {
                            Area = "Billing",
                            Reference = billRef,
                            Status = primaryBill.Status,
                            ImpactSummary = $"Draft billing will recalculate from ₱{combinedBillTotal:N2} to ₱{projectedBillTotal:N2} ({FormatNegVariance(totalNet)}).",
                            IsBlocker = false
                        });
                    }
                }
                else if (ticket.Status == MsapConstants.DispatchTicketStatus.Billed)
                {
                    cascadeRows.Add(new DispatchTicketCascadeRow
                    {
                        Area = "Billing",
                        Reference = "Linked Billing",
                        Status = "Billed",
                        ImpactSummary = "Ticket is marked Billed. Reopen the linked billing before voiding.",
                        IsBlocker = true
                    });
                    unwindSteps.Add("Reopen the linked billing back to For Posting.");
                }
                else
                {
                    cascadeRows.Add(new DispatchTicketCascadeRow
                    {
                        Area = "Billing",
                        Reference = "—",
                        Status = "Unbilled",
                        ImpactSummary = "No billing is linked yet; voiding removes this ticket from billable queue.",
                        IsBlocker = false
                    });
                }

                // 3. Other Tug Charge (AP) check
                var otcCharge = ticket.OtherTugChargeLine?.Charge;
                if (otcCharge != null)
                {
                    var isConfirmed = otcCharge.ConfirmedAt.HasValue;
                    cascadeRows.Add(new DispatchTicketCascadeRow
                    {
                        Area = "Other Tug Charge (AP)",
                        Reference = otcCharge.ProviderReference,
                        Status = isConfirmed ? "Confirmed" : "Draft",
                        ImpactSummary = isConfirmed
                            ? $"Confirmed AP charge (₱{apAmount:N2}) is recognized in IBS. Must reopen provider charge first."
                            : $"Draft provider charge allocation (₱{apAmount:N2}) will be zeroed/detached.",
                        IsBlocker = isConfirmed
                    });
                    if (isConfirmed)
                    {
                        unwindSteps.Add($"Reopen confirmed Other Tug Charge {otcCharge.ProviderReference} (reverses IBS AP liability).");
                    }
                }
                else
                {
                    cascadeRows.Add(new DispatchTicketCascadeRow
                    {
                        Area = "Other Tug Charge (AP)",
                        Reference = "—",
                        Status = "Clear",
                        ImpactSummary = "No provider charge linked to this ticket.",
                        IsBlocker = false
                    });
                }

                // 4. COS & Vessel Schedule check
                if (cos != null)
                {
                    var remainingActiveTickets = cosTickets
                        .Where(t => t.DispatchTicketId != ticket.DispatchTicketId && t.Status != MsapConstants.DispatchTicketStatus.Deleted)
                        .ToList();
                    var willCancelCos = schedule != null
                        && remainingActiveTickets.Count == 0
                        && schedule.ServiceEntries.All(e =>
                            e.CancelledAt.HasValue
                            || e.VesselScheduleServiceEntryId == ticket.VesselScheduleServiceEntryId
                            || cosTickets.Any(t => t.VesselScheduleServiceEntryId == e.VesselScheduleServiceEntryId && t.Status == MsapConstants.DispatchTicketStatus.Deleted));

                    if (willCancelCos)
                    {
                        cascadeRows.Add(new DispatchTicketCascadeRow
                        {
                            Area = "COS & Schedule",
                            Reference = cosNumber ?? $"COS #{cos.CustomerOrderSlipId}",
                            Status = "Auto-Cancel",
                            ImpactSummary = "LAST ACTIVE TICKET — Voiding will automatically CANCEL this COS and its Vessel Schedule.",
                            IsBlocker = true
                        });
                    }
                    else
                    {
                        cascadeRows.Add(new DispatchTicketCascadeRow
                        {
                            Area = "COS & Schedule",
                            Reference = cosNumber ?? $"COS #{cos.CustomerOrderSlipId}",
                            Status = cos.Status,
                            ImpactSummary = $"{remainingActiveTickets.Count} other active ticket(s) remain on this COS; COS stays open.",
                            IsBlocker = false
                        });
                    }
                }
                else
                {
                    cascadeRows.Add(new DispatchTicketCascadeRow
                    {
                        Area = "COS & Schedule",
                        Reference = "—",
                        Status = "Standalone",
                        ImpactSummary = "No parent COS linked to this ticket.",
                        IsBlocker = false
                    });
                }

                if (unwindSteps.Count > 0)
                {
                    unwindSteps.Add($"Void Dispatch Ticket #{ticket.DispatchNumber} and upload this signed authorization form.");
                }

                var vm = new DispatchTicketVoidAuthorizationFormViewModel
                {
                    DispatchTicketId = ticket.DispatchTicketId,
                    DispatchNumber = ticket.DispatchNumber,
                    CustomerOrderSlipId = ticket.CustomerOrderSlipId,
                    COSNumber = cosNumber,
                    FormReference = $"VOID-DT-{ticket.DispatchNumber}",
                    GeneratedAt = DateTimeHelper.GetCurrentPhilippineTime(),
                    PreparedBy = string.IsNullOrWhiteSpace(preparedBy) ? "System" : preparedBy.Trim(),
                    TicketStatus = ticket.Status,
                    IsFinalizedPeriod = isFinalized,
                    PeriodStatusLabel = periodLabel,
                    AccountingPeriodLabel = accountingPeriodLabel,
                    TicketDate = ticket.Date,
                    ServiceWindowDisplay = serviceWindow,
                    RawDurationHours = ticket.RawDurationHours,
                    TotalHours = ticket.TotalHours,
                    CustomerName = ticket.Customer?.CustomerName ?? "—",
                    VesselName = ticket.Vessel?.VesselName ?? "—",
                    VoyageNumber = ticket.VoyageNumber,
                    PortTerminal = portTerminal,
                    TugboatName = ticket.Tugboat?.TugboatName ?? "—",
                    IsSubcon = isSubcon,
                    ProviderName = ticket.Tugboat?.TugboatOwner?.TugboatOwnerName,
                    ServiceName = serviceName,
                    BasicNetRevenue = basicNet,
                    BafNetRevenue = bafNet,
                    TotalNetRevenue = totalNet,
                    SbmaShareAmount = sbmaAmount,
                    ApOtherTugs = apAmount,
                    VarianceRows = varianceRows,
                    AffectedReports = affectedReports,
                    CascadeRows = cascadeRows,
                    RequiredUnwindSteps = unwindSteps
                };

                return ServiceResult<DispatchTicketVoidAuthorizationFormViewModel>.Success(vm);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to build void authorization form for dispatch ticket {TicketId}", id);
                return ServiceResult<DispatchTicketVoidAuthorizationFormViewModel>.Failure(ExceptionHelper.GetErrorMessage(ex));
            }
        }

        public async Task<ServiceResult> RestoreTicketAsync(int id, string username, CancellationToken cancellationToken)
        {
            try
            {
                if (!await IsTicketCustomerOrderSlipEditableAsync(id, cancellationToken))
                {
                    return ServiceResult.Failure("Cannot restore ticket — parent COS is closed or cancelled.");
                }

                var model = await unitOfWork.DispatchTicket.GetAsync(dt => dt.DispatchTicketId == id, cancellationToken);
                if (model == null)
                {
                    return ServiceResult.Failure("Ticket not found.", ServiceResultStatus.NotFound);
                }

                var guard = await GuardClosedPeriodAsync(model.Date, cancellationToken);
                if (guard != null)
                {
                    return guard;
                }

                if (model.Status != MsapConstants.DispatchTicketStatus.Deleted)
                {
                    return ServiceResult.Failure("Ticket is not in a deleted state.");
                }

                var restoredInput = new DispatchTicketViewModel();
                restoredInput.FromEntity(model);
                var readinessError = await ValidateReadyAsync(restoredInput, cancellationToken, canEditWateringRate: false);
                if (readinessError != null)
                {
                    return ServiceResult.Failure(readinessError);
                }

                await unitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    if (model.CustomerOrderSlipId.HasValue)
                    {
                        var booking = await unitOfWork.VesselSchedule.GetAsync(s => s.CustomerOrderSlipId == model.CustomerOrderSlipId, cancellationToken);
                        if (booking != null)
                        {
                            booking = await unitOfWork.VesselSchedule.GetForUpdateAsync(booking.VesselScheduleId, cancellationToken);
                        }
                        var parent = await unitOfWork.CustomerOrderSlip.GetForUpdateAsync(model.CustomerOrderSlipId.Value, cancellationToken);
                        if (parent?.Status != MsapConstants.CustomerOrderSlipStatus.Open ||
                            booking?.Status is MsapConstants.VesselScheduleStatus.Completed or MsapConstants.VesselScheduleStatus.Cancelled)
                        {
                            throw new InvalidOperationException("Cannot restore a ticket under a closed, cancelled or operationally completed booking.");
                        }
                    }
                    readinessError = await ValidateReadyAsync(restoredInput, cancellationToken, canEditWateringRate: false);
                    if (readinessError != null)
                    {
                        throw new InvalidOperationException(readinessError);
                    }
                    model.Status = MsapConstants.DispatchTicketStatus.ForTariff;
                    model.COSNumber = restoredInput.COSNumber;

                    var readyBooking = await unitOfWork.VesselSchedule.GetAsync(x => x.CustomerOrderSlipId == model.CustomerOrderSlipId, cancellationToken);
                    var readySchedule = readyBooking == null ? null : await unitOfWork.VesselSchedule.GetScheduleWithDetailsAsync(readyBooking.VesselScheduleId, cancellationToken);
                    if (readySchedule == null)
                    {
                        throw new InvalidOperationException("The approved schedule is unavailable.");
                    }
                    string? chargeError = await ScheduledTicketCharges.ApplyAsync(unitOfWork, model, readySchedule, username, cancellationToken);
                    await RefreshSbmaAsync(model, cancellationToken);

                    model.EditedBy = username;
                    model.EditedDate = DateTimeHelper.GetCurrentPhilippineTime();

                    await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username, $"Restored dispatch ticket #{model.DispatchNumber}{(chargeError == null ? "" : $"; Awaiting rate: {chargeError}")}", "Dispatch Ticket", model.DispatchTicketId, model.DispatchNumber), cancellationToken);
                    await unitOfWork.SaveAsync(cancellationToken);
                }, cancellationToken);

                return ServiceResult.Success($"Dispatch Ticket #{model.DispatchNumber} restored successfully.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to restore ticket");
                return ServiceResult.Failure($"Failed to restore ticket: {ExceptionHelper.GetErrorMessage(ex)}");
            }
        }

        public async Task<(IEnumerable<DispatchTicket> Data, int RecordsFiltered, int TotalRecords)> GetPagedDispatchTicketsAsync(DataTablesParameters parameters, string filterType, CancellationToken cancellationToken)
        {
            return await unitOfWork.DispatchTicket.GetPagedDispatchTicketsAsync(parameters, filterType, cancellationToken);
        }

        public async Task<bool> IsCustomerOrderSlipEditableAsync(int? customerOrderSlipId, CancellationToken cancellationToken)
        {
            return await unitOfWork.DispatchTicket.IsCustomerOrderSlipEditableAsync(customerOrderSlipId, cancellationToken);
        }

        private async Task<bool> IsTicketCustomerOrderSlipEditableAsync(int dispatchTicketId, CancellationToken cancellationToken)
        {
            var ticket = await unitOfWork.DispatchTicket.GetAsync(dt => dt.DispatchTicketId == dispatchTicketId, cancellationToken);
            return ticket != null && await IsCustomerOrderSlipEditableAsync(ticket.CustomerOrderSlipId, cancellationToken);
        }

        public async Task<List<SelectListItem>> GetTerminalsByPortAsync(int portId, CancellationToken cancellationToken)
        {
            var terminals = await unitOfWork.Terminal.GetAllAsync(t => t.PortId == portId, cancellationToken);
            return terminals.Select(t => new SelectListItem
            {
                Value = t.TerminalId.ToString(),
                Text = t.TerminalName
            }).ToList();
        }

        public async Task<DispatchTicketViewModel> PopulateSelectListsAsync(DispatchTicketViewModel viewModel, CancellationToken cancellationToken)
        {
            if (viewModel.VesselScheduleServiceEntryId.HasValue && viewModel.CustomerOrderSlipId.HasValue)
            {
                var booking = await unitOfWork.VesselSchedule.GetAsync(s => s.CustomerOrderSlipId == viewModel.CustomerOrderSlipId, cancellationToken);
                var details = booking == null ? null : await unitOfWork.VesselSchedule.GetScheduleWithDetailsAsync(booking.VesselScheduleId, cancellationToken);
                var entry = details?.ServiceEntries.SingleOrDefault(e => e.VesselScheduleServiceEntryId == viewModel.VesselScheduleServiceEntryId);
                if (entry != null)
                {
                    viewModel.TugBoatId = entry.TugboatId;
                    viewModel.ServiceId = entry.ServiceId;
                    viewModel.ServiceNumber = entry.Service?.ServiceNumber;
                }
            }
            if (string.IsNullOrEmpty(viewModel.ServiceNumber) && viewModel.ServiceId > 0)
            {
                var service = await unitOfWork.Service.GetAsync(s => s.ServiceId == viewModel.ServiceId, cancellationToken);
                viewModel.ServiceNumber = service?.ServiceNumber;
            }
            viewModel = await unitOfWork.DispatchTicket.GetDispatchTicketSelectLists(viewModel, cancellationToken);
            viewModel.Customers = await unitOfWork.GetCustomerListAsyncById(cancellationToken);
            return viewModel;
        }

        private async Task<string?> ValidateReadyAsync(DispatchTicketViewModel model, CancellationToken ct, bool canEditWateringRate = true)
        {
            var results = new List<ValidationResult>();
            if (!Validator.TryValidateObject(model, new ValidationContext(model), results, true))
            {
                return results[0].ErrorMessage;
            }
            var skipClosedPeriodGuard = false;
            if (model.DispatchTicketId.HasValue)
            {
                var existing = await unitOfWork.DispatchTicket.GetAsync(t => t.DispatchTicketId == model.DispatchTicketId.Value, ct);
                skipClosedPeriodGuard = existing?.PeriodStatus is MsapPeriodStatus.Final or MsapPeriodStatus.Adjusted || existing?.BillingId.HasValue == true;
            }
            var error = await ValidateExpectedActualAsync(model, ct, skipClosedPeriodGuard, canEditWateringRate);
            if (error != null)
            {
                return error;
            }

            var parent = await unitOfWork.CustomerOrderSlip.GetAsync(x => x.CustomerOrderSlipId == model.CustomerOrderSlipId, ct);
            var booking = await unitOfWork.VesselSchedule.GetAsync(x => x.CustomerOrderSlipId == model.CustomerOrderSlipId, ct);
            var schedule = booking == null ? null : await unitOfWork.VesselSchedule.GetScheduleWithDetailsAsync(booking.VesselScheduleId, ct);
            var entry = schedule?.ServiceEntries.SingleOrDefault(x => x.VesselScheduleServiceEntryId == model.VesselScheduleServiceEntryId);
            if (parent == null || schedule == null || entry == null)
            {
                return "Select a COS service before saving its ticket.";
            }
            if (entry.CancelledAt.HasValue || entry.TugboatId != model.TugBoatId || entry.ServiceId != model.ServiceId
                || schedule.Status == MsapConstants.VesselScheduleStatus.Cancelled)
            {
                return "The ticket must match an active COS service requirement.";
            }

            model.CustomerId = parent.CustomerId;
            model.VesselId = parent.VesselId;
            model.PortId = parent.PortId;
            model.TerminalId = parent.TerminalId;
            model.VoyageNumber = parent.VoyageNumber;
            model.COSNumber = parent.CustomerOrderSlipNumber;
            return null;
        }

        private async Task RefreshSbmaAsync(DispatchTicket ticket, CancellationToken ct)
        {
            if (!ticket.CustomerOrderSlipId.HasValue)
            {
                return;
            }
            var schedule = await unitOfWork.VesselSchedule.GetAsync(x => x.CustomerOrderSlipId == ticket.CustomerOrderSlipId, ct);
            List<DispatchTicket> siblings = (await unitOfWork.DispatchTicket.GetAllAsync(x => x.CustomerOrderSlipId == ticket.CustomerOrderSlipId, ct)).ToList();
            Dictionary<int, decimal> amounts = SbmaShareCalculator.Allocate(
                siblings.Where(x => x.Status != MsapConstants.DispatchTicketStatus.Deleted), schedule?.SbmaEnabled == true);
            foreach (DispatchTicket sibling in siblings)
            {
                decimal amount = amounts.GetValueOrDefault(sibling.DispatchTicketId);
                if (amount == sibling.SbmaShareAmount)
                {
                    continue;
                }
                var isSiblingAdjustable = sibling.PeriodStatus is MsapPeriodStatus.Final or MsapPeriodStatus.Adjusted || sibling.BillingId.HasValue;
                if (sibling.Status == MsapConstants.DispatchTicketStatus.Billed
                    || (!isSiblingAdjustable
                        && (await GuardClosedPeriodAsync(sibling.Date, ct) != null
                            || sibling.DateLeft.HasValue && await GuardClosedPeriodAsync(sibling.DateLeft.Value, ct) != null
                            || sibling.DateArrived.HasValue && await GuardClosedPeriodAsync(sibling.DateArrived.Value, ct) != null)))
                {
                    throw new InvalidOperationException("SBMA rounding would change a billed or closed-period ticket.");
                }
                sibling.SbmaShareAmount = amount;
            }
        }

        private async Task SyncDraftBillingAmountsAsync(int billingId, CancellationToken ct, string? username = null, int? excludingTicketId = null)
        {
            var selected = await unitOfWork.Billing.GetAsync(b => b.MsapBillingId == billingId, ct);
            if (selected == null)
            {
                return;
            }
            var basic = selected.BasicBilling ?? selected;
            if (basic.Status != MsapConstants.BillingStatus.ForPosting)
            {
                return;
            }
            var tickets = (await unitOfWork.DispatchTicket.GetAllAsync(
                t => t.BillingId == basic.MsapBillingId
                    && t.Status != MsapConstants.DispatchTicketStatus.Deleted
                    && (!excludingTicketId.HasValue || t.DispatchTicketId != excludingTicketId.Value), ct)).ToList();
            if (tickets.Count == 0 && await TryDiscardEmptyDraftPairAsync(basic, username ?? "System", ct))
            {
                return;
            }
            basic.DispatchAmount = tickets.Sum(t => t.DispatchNetRevenue);
            var baf = tickets.Sum(t => t.BAFNetRevenue);
            basic.BAFAmount = basic.BafBilling != null ? 0m : baf;
            basic.Amount = basic.Balance = basic.DispatchAmount + basic.BAFAmount;
            if (basic.BafBilling is { Status: MsapConstants.BillingStatus.ForPosting } bafBill)
            {
                bafBill.BAFAmount = baf;
                bafBill.Amount = bafBill.Balance = baf;
            }
        }

        private async Task<bool> TryDiscardEmptyDraftPairAsync(Billing basic, string username, CancellationToken ct)
        {
            var pair = new List<Billing> { basic };
            if (basic.BafBilling != null)
            {
                pair.Add(basic.BafBilling);
            }

            var canDiscardAll = pair.All(b =>
                b.Status == MsapConstants.BillingStatus.ForPosting
                && b.AmountPaid == 0m
                && !b.IsPaid
                && !b.CollectionId.HasValue
                && !b.ApprovedRevision.HasValue
                && !b.ApprovedAt.HasValue
                && string.IsNullOrEmpty(b.ApprovedByUserId)
                && !b.UnpostedDate.HasValue
                && string.IsNullOrEmpty(b.UnpostedBy)
                && b.PeriodStatus is null);
            if (!canDiscardAll)
            {
                return false;
            }

            var salesBookIds = await unitOfWork.Billing.GetBillingIdsWithSalesBookAsync(pair.Select(b => b.MsapBillingId).ToList(), ct);
            if (salesBookIds.Count > 0)
            {
                return false;
            }

            foreach (var bill in pair.AsEnumerable().Reverse())
            {
                await unitOfWork.Billing.RemoveAsync(bill, ct);
                await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username, $"Discarded empty draft billing #{bill.MsapBillingNumber} after all linked tickets were voided.", "Billing", bill.MsapBillingId, bill.MsapBillingNumber), ct);
            }
            return true;
        }

        private async Task DeleteFilesAsync(IEnumerable<string?> names)
        {
            foreach (string name in names.Where(x => !string.IsNullOrEmpty(x)).Cast<string>())
            {
                try
                {
                    await cloudStorageService.DeleteFileAsync(name);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Could not remove dispatch attachment {FileName}", name);
                }
            }
        }

        private async Task<bool> IsWateringServiceAsync(int serviceId, CancellationToken ct)
        {
            if (serviceId <= 0)
            {
                return false;
            }
            var service = await unitOfWork.Service.GetAsync(s => s.ServiceId == serviceId, ct);
            return MsapConstants.IsWateringService(service?.ServiceNumber);
        }

        private async Task<string?> ValidateExpectedActualAsync(DispatchTicketViewModel model, CancellationToken ct, bool skipClosedPeriodGuard = false, bool canEditWateringRate = true)
        {
            if (string.IsNullOrWhiteSpace(model.DispatchNumber) || model.DispatchNumber.Trim().Length > 20
                || !model.DateLeft.HasValue || !model.DateArrived.HasValue || !model.TimeLeft.HasValue || !model.TimeArrived.HasValue)
            {
                return "Enter the actual ticket number and complete start and end dates/times.";
            }
            var start = model.DateLeft.Value.ToDateTime(model.TimeLeft.Value);
            var end = model.DateArrived.Value.ToDateTime(model.TimeArrived.Value);
            if (end <= start || end > DateTimeHelper.GetCurrentPhilippineTime())
            {
                return "Actual end must be after start and cannot be in the future.";
            }
            if (!model.TugMasterId.HasValue || await unitOfWork.TugMaster.GetAsync(t => t.TugMasterId == model.TugMasterId, ct) == null)
            {
                return "Choose a valid tug master for the actual service.";
            }
            if (model.Date == default || model.Date > DateOnly.FromDateTime(DateTimeHelper.GetCurrentPhilippineTime()))
            {
                return "Enter a valid actual ticket date that is not in the future.";
            }
            if (await IsWateringServiceAsync(model.ServiceId, ct))
            {
                if (!model.Tons.HasValue || model.Tons.Value <= 0m)
                {
                    return "Enter the watering tons (greater than 0).";
                }
                if (canEditWateringRate && (!model.DispatchRate.HasValue || model.DispatchRate.Value <= 0m))
                {
                    return "Enter a watering rate greater than 0.";
                }
            }
            if (skipClosedPeriodGuard)
            {
                return null;
            }
            return (await GuardClosedPeriodAsync(model.DateArrived.Value, ct))?.Message
                ?? (await GuardClosedPeriodAsync(model.DateLeft.Value, ct))?.Message
                ?? (await GuardClosedPeriodAsync(model.Date, ct))?.Message;
        }

        public static async Task<bool> IsSupportedImageAsync(IFormFile file, CancellationToken ct)
        {
            const long maxImageBytes = 10 * 1024 * 1024;
            var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
            var contentTypeValid = extension switch
            {
                ".jpg" or ".jpeg" => string.Equals(file.ContentType, "image/jpeg", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(file.ContentType, "image/jpg", StringComparison.OrdinalIgnoreCase),
                ".png" => string.Equals(file.ContentType, "image/png", StringComparison.OrdinalIgnoreCase),
                ".gif" => string.Equals(file.ContentType, "image/gif", StringComparison.OrdinalIgnoreCase),
                ".webp" => string.Equals(file.ContentType, "image/webp", StringComparison.OrdinalIgnoreCase),
                _ => false
            };

            if (!contentTypeValid || file.Length is <= 0 or > maxImageBytes)
            {
                return false;
            }

            var header = new byte[12];
            await using var stream = file.OpenReadStream();
            var count = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
            return extension switch
            {
                ".jpg" or ".jpeg" => count >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF,
                ".png" => count >= 8 && header.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }),
                ".gif" => count >= 6 && (header.AsSpan(0, 6).SequenceEqual("GIF87a"u8) || header.AsSpan(0, 6).SequenceEqual("GIF89a"u8)),
                ".webp" => count >= 12 && header.AsSpan(0, 4).SequenceEqual("RIFF"u8) && header.AsSpan(8, 4).SequenceEqual("WEBP"u8),
                _ => false
            };
        }

        public static async Task<bool> IsSupportedVideoAsync(IFormFile file, CancellationToken ct)
        {
            const long maxVideoBytes = 50 * 1024 * 1024;
            var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
            var contentTypeValid = extension switch
            {
                ".mp4" => string.Equals(file.ContentType, "video/mp4", StringComparison.OrdinalIgnoreCase),
                ".mov" => string.Equals(file.ContentType, "video/quicktime", StringComparison.OrdinalIgnoreCase),
                ".webm" => string.Equals(file.ContentType, "video/webm", StringComparison.OrdinalIgnoreCase),
                ".avi" => string.Equals(file.ContentType, "video/x-msvideo", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(file.ContentType, "video/avi", StringComparison.OrdinalIgnoreCase),
                ".mkv" => string.Equals(file.ContentType, "video/x-matroska", StringComparison.OrdinalIgnoreCase),
                _ => false
            };

            if (!contentTypeValid || file.Length is <= 0 or > maxVideoBytes)
            {
                return false;
            }

            var header = new byte[12];
            await using var stream = file.OpenReadStream();
            var count = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
            return extension switch
            {
                ".mp4" => count >= 8 && header.AsSpan(4, 4).SequenceEqual("ftyp"u8),
                ".mov" => count >= 8 && (header.AsSpan(4, 4).SequenceEqual("ftyp"u8)
                    || header.AsSpan(4, 4).SequenceEqual("moov"u8)
                    || header.AsSpan(4, 4).SequenceEqual("mdat"u8)
                    || header.AsSpan(4, 4).SequenceEqual("wide"u8)
                    || header.AsSpan(4, 4).SequenceEqual("free"u8)),
                ".webm" or ".mkv" => count >= 4 && header.AsSpan(0, 4).SequenceEqual(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }),
                ".avi" => count >= 12 && header.AsSpan(0, 4).SequenceEqual("RIFF"u8) && header.AsSpan(8, 4).SequenceEqual("AVI "u8),
                _ => false
            };
        }

        private async Task<ServiceResult?> GuardClosedPeriodAsync(DateOnly date, CancellationToken ct)
        {
            if (await unitOfWork.PostedPeriod.IsMonthClosedAsync(date.Year, date.Month, ct))
            {
                return ServiceResult.Failure($"Cannot modify: {date:MMMM yyyy} is closed.");
            }

            return null;
        }
    }
}
