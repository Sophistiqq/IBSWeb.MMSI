using IBS.DataAccess.MSAP.Repository.IRepository;
using IBS.Models.MSAP;
using IBS.Models.MSAP.Enums;
using IBS.Models.MSAP.ViewModels;
using IBS.Services.MSAP.AccessControl;
using IBS.Utility.MSAP.Constants;
using IBS.Utility.MSAP.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Logging;
using IBS.DTOs.MSAP;
using static IBS.Utility.MSAP.Constants.TaxConstants;

namespace IBS.Services.MSAP
{
    public class BillingService(
        IUnitOfWork unitOfWork,
        CustomerOrderSlipService customerOrderSlipService,
        ILogger<BillingService> logger,
        IAccessControlService accessControl,
        ICloudStorageService? cloudStorageService = null)
    {
        public static bool CanPrint(Billing billing)
        {
            return (billing.Status is MsapConstants.BillingStatus.ForCollection or MsapConstants.BillingStatus.Collected)
                && billing.ApprovedRevision == billing.Revision
                && !string.IsNullOrEmpty(billing.ApprovedByUserId) && billing.ApprovedAt.HasValue;
        }

        public async Task<Billing?> GetBillingByIdAsync(int id, CancellationToken cancellationToken)
        {
            return await unitOfWork.Billing.GetAsync(b => b.MsapBillingId == id, cancellationToken);
        }

        public async Task<ServiceResult<int>> CreateBillingAsync(Billing model, string username, string company, CancellationToken cancellationToken)
        {
            try
            {
                await unitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    model.MsapBillingId = 0;
                    model.BasicBillingId = null;
                    model.BasicBilling = null;
                    model.BafBilling = null;
                    if (!model.CustomerOrderSlipId.HasValue)
                    {
                        throw new InvalidOperationException("Select a COS before preparing billing.");
                    }
                    var schedule = await unitOfWork.VesselSchedule.GetAsync(s => s.CustomerOrderSlipId == model.CustomerOrderSlipId, cancellationToken);
                    if (schedule != null)
                    {
                        await unitOfWork.VesselSchedule.GetForUpdateAsync(schedule.VesselScheduleId, cancellationToken);
                    }
                    await unitOfWork.CustomerOrderSlip.GetForUpdateAsync(model.CustomerOrderSlipId.Value, cancellationToken);
                    var existingDraft = await unitOfWork.Billing.GetAsync(
                        b => b.CustomerOrderSlipId == model.CustomerOrderSlipId.Value && b.Status == MsapConstants.BillingStatus.ForPosting && b.BasicBillingId == null,
                        cancellationToken);
                    if (existingDraft != null)
                    {
                        var lockIds = new[] { existingDraft.MsapBillingId, existingDraft.BafBilling?.MsapBillingId ?? existingDraft.MsapBillingId }
                            .Distinct()
                            .OrderBy(v => v);
                        foreach (var lockId in lockIds)
                        {
                            _ = await unitOfWork.Billing.GetForUpdateAsync(lockId, cancellationToken)
                                ?? throw new InvalidOperationException("This billing draft no longer exists.");
                        }
                        if (existingDraft.Status != MsapConstants.BillingStatus.ForPosting
                            || (existingDraft.BafBilling != null && existingDraft.BafBilling.Status != MsapConstants.BillingStatus.ForPosting))
                        {
                            throw new InvalidOperationException($"Billing #{existingDraft.MsapBillingNumber} is no longer in For Posting status.");
                        }
                        model.SeparateBaf = existingDraft.BafBilling != null;
                    }
                    await unitOfWork.Billing.AcquireBillingNumberLockAsync(cancellationToken);
                    var prepared = await PrepareBillingAsync(model, username, company, cancellationToken);
                    if (!prepared.IsSuccess || prepared.Data == null)
                    {
                        throw new InvalidOperationException(prepared.Message ?? "Unable to prepare billing.");
                    }
                    var sbmaSuffix = model.SbmaEnabled.HasValue ? $"; SBMA: {model.SbmaEnabled.Value}" : string.Empty;
                    if (existingDraft != null)
                    {
                        var oldDraftDate = existingDraft.Date;
                        var fieldDiffs = new List<MsapFieldChange>();
                        void TrackDiff(string field, string label, object? beforeVal, object? afterVal)
                        {
                            var bStr = beforeVal?.ToString() ?? "";
                            var aStr = afterVal?.ToString() ?? "";
                            if (bStr != aStr)
                            {
                                fieldDiffs.Add(new MsapFieldChange { Field = field, Label = label, Before = bStr, After = aStr });
                            }
                        }

                        TrackDiff("MsapBillingNumber", "Billing Number", existingDraft.MsapBillingNumber, model.MsapBillingNumber);
                        TrackDiff("Date", "Billing Date", existingDraft.Date.ToString("yyyy-MM-dd"), model.Date.ToString("yyyy-MM-dd"));
                        TrackDiff("BilledTo", "Billed To", existingDraft.BilledTo, model.BilledTo);
                        TrackDiff("PrincipalId", "Principal", existingDraft.PrincipalId, model.PrincipalId);
                        TrackDiff("Terms", "Payment Terms", existingDraft.Terms, model.Terms);
                        TrackDiff("DueDate", "Due Date", existingDraft.DueDate.ToString("yyyy-MM-dd"), model.DueDate.ToString("yyyy-MM-dd"));
                        TrackDiff("Remarks", "Billing Remarks", existingDraft.Remarks, model.Remarks);
                        TrackDiff("DispatchAmount", "Dispatch Amount", existingDraft.DispatchAmount.ToString("N2"), model.DispatchAmount.ToString("N2"));
                        TrackDiff("BAFAmount", "BAF Amount", existingDraft.BAFAmount.ToString("N2"), model.BAFAmount.ToString("N2"));
                        TrackDiff("Amount", "Total Amount", existingDraft.Amount.ToString("N2"), model.Amount.ToString("N2"));
                        TrackDiff("AgencyIncentiveName", "Agency Incentive Representative", existingDraft.AgencyIncentiveName, model.AgencyIncentiveName);
                        TrackDiff("AgencyIncentiveAmount", "Agency Incentive Amount", existingDraft.AgencyIncentiveAmount.ToString("N2"), model.AgencyIncentiveAmount.ToString("N2"));
                        TrackDiff("AgentCommissionName", "Agent Commission Representative", existingDraft.AgentCommissionName, model.AgentCommissionName);
                        TrackDiff("AgentCommissionAmount", "Agent Commission Amount", existingDraft.AgentCommissionAmount.ToString("N2"), model.AgentCommissionAmount.ToString("N2"));
                        TrackDiff("IsVatable", "VAT", existingDraft.IsVatable ? "VAT" : "Non-VAT", model.IsVatable ? "VAT" : "Non-VAT");
                        TrackDiff("IsVatInclusive", "VAT Basis", existingDraft.IsVatInclusive ? "VAT inclusive" : "VAT exclusive", model.IsVatInclusive ? "VAT inclusive" : "VAT exclusive");
                        TrackDiff("PrintWht", "Print Withholding", existingDraft.PrintWht ? "Yes" : "No", model.PrintWht ? "Yes" : "No");
                        TrackDiff("PrintDiscount", "Print Discount", existingDraft.PrintDiscount ? "Yes" : "No", model.PrintDiscount ? "Yes" : "No");

                        existingDraft.MsapBillingNumber = model.MsapBillingNumber;
                        existingDraft.Date = model.Date;
                        existingDraft.DueDate = model.DueDate;
                        existingDraft.Year = model.Year;
                        existingDraft.BilledTo = model.BilledTo;
                        existingDraft.PrincipalId = model.PrincipalId;
                        existingDraft.Principal = model.Principal;
                        existingDraft.IsPrincipal = model.IsPrincipal;
                        existingDraft.Terms = model.Terms;
                        existingDraft.Remarks = model.Remarks;
                        existingDraft.IsVatable = model.IsVatable;
                        existingDraft.IsVatInclusive = model.IsVatInclusive;
                        existingDraft.PrintWht = model.PrintWht;
                        existingDraft.PrintDiscount = model.PrintDiscount;
                        existingDraft.IsUndocumented = model.IsUndocumented;
                        existingDraft.DiscountOnTariff = model.DiscountOnTariff;
                        existingDraft.DiscountOnBaf = model.DiscountOnBaf;
                        existingDraft.Discount = model.Discount;
                        existingDraft.AgencyIncentiveRepresentativeId = model.AgencyIncentiveRepresentativeId;
                        existingDraft.AgencyIncentiveName = model.AgencyIncentiveName;
                        existingDraft.AgencyIncentiveMode = model.AgencyIncentiveMode;
                        existingDraft.AgencyIncentiveBase = model.AgencyIncentiveBase;
                        existingDraft.AgencyIncentiveRate = model.AgencyIncentiveRate;
                        existingDraft.AgencyIncentiveAmount = model.AgencyIncentiveAmount;
                        existingDraft.AgentCommissionRepresentativeId = model.AgentCommissionRepresentativeId;
                        existingDraft.AgentCommissionName = model.AgentCommissionName;
                        existingDraft.AgentCommissionMode = model.AgentCommissionMode;
                        existingDraft.AgentCommissionBase = model.AgentCommissionBase;
                        existingDraft.AgentCommissionRate = model.AgentCommissionRate;
                        existingDraft.AgentCommissionAmount = model.AgentCommissionAmount;
                        existingDraft.DispatchAmount = model.DispatchAmount;
                        existingDraft.BAFAmount = model.BAFAmount;
                        existingDraft.Amount = model.Amount;
                        existingDraft.Balance = model.Balance;
                        existingDraft.EditedBy = username;
                        existingDraft.EditedDate = DateTimeHelper.GetCurrentPhilippineTime();

                        if (existingDraft.BafBilling != null && model.BafBilling != null)
                        {
                            existingDraft.BafBilling.MsapBillingNumber = model.BafBilling.MsapBillingNumber;
                            existingDraft.BafBilling.Date = model.BafBilling.Date;
                            existingDraft.BafBilling.DueDate = model.BafBilling.DueDate;
                            existingDraft.BafBilling.Year = model.BafBilling.Year;
                            existingDraft.BafBilling.BilledTo = model.BafBilling.BilledTo;
                            existingDraft.BafBilling.PrincipalId = model.BafBilling.PrincipalId;
                            existingDraft.BafBilling.Principal = model.BafBilling.Principal;
                            existingDraft.BafBilling.IsPrincipal = model.BafBilling.IsPrincipal;
                            existingDraft.BafBilling.Terms = model.BafBilling.Terms;
                            existingDraft.BafBilling.Remarks = model.BafBilling.Remarks;
                            existingDraft.BafBilling.IsVatable = model.BafBilling.IsVatable;
                            existingDraft.BafBilling.IsVatInclusive = model.BafBilling.IsVatInclusive;
                            existingDraft.BafBilling.PrintWht = model.BafBilling.PrintWht;
                            existingDraft.BafBilling.PrintDiscount = model.BafBilling.PrintDiscount;
                            existingDraft.BafBilling.IsUndocumented = model.BafBilling.IsUndocumented;
                            existingDraft.BafBilling.DiscountOnTariff = model.BafBilling.DiscountOnTariff;
                            existingDraft.BafBilling.DiscountOnBaf = model.BafBilling.DiscountOnBaf;
                            existingDraft.BafBilling.Discount = model.BafBilling.Discount;
                            existingDraft.BafBilling.BAFAmount = model.BafBilling.BAFAmount;
                            existingDraft.BafBilling.Amount = model.BafBilling.Amount;
                            existingDraft.BafBilling.Balance = model.BafBilling.Balance;
                            existingDraft.BafBilling.EditedBy = username;
                            existingDraft.BafBilling.EditedDate = existingDraft.EditedDate;
                        }

                        foreach (var ticket in model.PaidDispatchTickets!)
                        {
                            ticket.BillingId = existingDraft.MsapBillingId;
                            ticket.Billing = existingDraft;
                        }

                        fieldDiffs.AddRange(model.PendingBasisDiffs);
                        if (existingDraft.PeriodStatus is MsapPeriodStatus.Final or MsapPeriodStatus.Adjusted && fieldDiffs.Count > 0)
                        {
                            if (existingDraft.PeriodStatus == MsapPeriodStatus.Final)
                            {
                                existingDraft.PeriodStatus = MsapPeriodStatus.Adjusted;
                                fieldDiffs.Insert(0, new MsapFieldChange { Field = "PeriodStatus", Label = "Period Status", Before = MsapPeriodStatus.Final, After = MsapPeriodStatus.Adjusted });
                            }
                            await unitOfWork.MsapAdjustmentLog.AddAsync(new MsapAdjustmentLog
                            {
                                DocumentType = "Billing",
                                RecordId = existingDraft.MsapBillingId,
                                ReferenceNumber = existingDraft.MsapBillingNumber,
                                Reason = existingDraft.UnpostRemarks ?? "Billing commercial settings revised",
                                ChangesJson = System.Text.Json.JsonSerializer.Serialize(fieldDiffs),
                                EditedBy = username,
                                EditedDate = existingDraft.EditedDate.Value
                            }, cancellationToken);
                        }
                        else if (fieldDiffs.Any(d => d.Field is nameof(Billing.Terms) or nameof(Billing.MsapBillingNumber) or nameof(Billing.BilledTo) or nameof(Billing.PrincipalId)))
                        {
                            var draftDefaultTerms = (existingDraft.Principal?.Terms ?? model.Customer?.CustomerTerms)?.Trim();
                            if (string.IsNullOrWhiteSpace(draftDefaultTerms))
                            {
                                draftDefaultTerms = "COD";
                            }
                            var draftBills = existingDraft.BafBilling != null
                                ? new[] { existingDraft, existingDraft.BafBilling }
                                : new[] { existingDraft };
                            foreach (var draftBill in draftBills)
                            {
                                var priorLogs = await unitOfWork.MsapAdjustmentLog.GetAllAsync(
                                    a => a.DocumentType == "Billing" && a.RecordId == draftBill.MsapBillingId,
                                    cancellationToken);
                                var latestPriorLog = priorLogs
                                    .OrderByDescending(a => a.EditedDate)
                                    .ThenByDescending(a => a.Id)
                                    .FirstOrDefault();
                                var priorChanges = new List<MsapFieldChange>();
                                if (!string.IsNullOrWhiteSpace(latestPriorLog?.ChangesJson))
                                {
                                    try
                                    {
                                        priorChanges = System.Text.Json.JsonSerializer.Deserialize<List<MsapFieldChange>>(latestPriorLog.ChangesJson) ?? [];
                                    }
                                    catch (System.Text.Json.JsonException)
                                    {
                                        priorChanges = [];
                                    }
                                }
                                var priorTermsChange = priorChanges.FirstOrDefault(c => c.Field == nameof(Billing.Terms));
                                var activeChanges = priorChanges
                                    .Where(c => c.Field != nameof(Billing.Terms))
                                    .ToList();
                                var isDraftTermsOverride = !string.IsNullOrWhiteSpace(draftBill.Terms)
                                    && !string.Equals(draftBill.Terms.Trim(), draftDefaultTerms, StringComparison.OrdinalIgnoreCase);
                                if (isDraftTermsOverride)
                                {
                                    activeChanges.Add(new MsapFieldChange
                                    {
                                        Field = nameof(Billing.Terms),
                                        Label = "Payment Terms",
                                        Before = draftDefaultTerms,
                                        After = draftBill.Terms
                                    });
                                }
                                var termsOverrideStateChanged = isDraftTermsOverride
                                    ? priorTermsChange == null
                                        || !string.Equals(priorTermsChange.Before, draftDefaultTerms, StringComparison.OrdinalIgnoreCase)
                                        || !string.Equals(priorTermsChange.After, draftBill.Terms, StringComparison.OrdinalIgnoreCase)
                                    : priorTermsChange != null;
                                if (termsOverrideStateChanged)
                                {
                                    var draftReasonParts = new List<string>();
                                    if (activeChanges.Any(c => c.Field == nameof(Billing.MsapBillingNumber)))
                                    {
                                        var seriesChange = activeChanges.First(c => c.Field == nameof(Billing.MsapBillingNumber));
                                        draftReasonParts.Add($"BIR invoice series override ({seriesChange.Before}, prepared {seriesChange.After})");
                                    }
                                    if (isDraftTermsOverride)
                                    {
                                        draftReasonParts.Add($"Payment terms override (default {draftDefaultTerms}, prepared {draftBill.Terms})");
                                    }
                                    var draftReason = draftReasonParts.Count > 0
                                        ? string.Join("; ", draftReasonParts)
                                        : "Payment terms restored to master file default";
                                    await unitOfWork.MsapAdjustmentLog.AddAsync(new MsapAdjustmentLog
                                    {
                                        DocumentType = "Billing",
                                        RecordId = draftBill.MsapBillingId,
                                        ReferenceNumber = draftBill.MsapBillingNumber,
                                        Reason = draftReason,
                                        ChangesJson = System.Text.Json.JsonSerializer.Serialize(activeChanges),
                                        EditedBy = username,
                                        EditedDate = existingDraft.EditedDate.Value
                                    }, cancellationToken);
                                }
                            }
                        }

                        var redateNote = oldDraftDate != model.Date
                            ? $" Re-dated from {oldDraftDate:yyyy-MM-dd} to {model.Date:yyyy-MM-dd}."
                            : string.Empty;
                        await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username,
                            $"Updated Billing #{existingDraft.MsapBillingNumber} (rev {existingDraft.Revision}).{redateNote} COS discount: {model.CosDiscountPercent}; skipped: {model.SkipCosDiscount}{sbmaSuffix}.",
                            "Billing", existingDraft.MsapBillingId, existingDraft.MsapBillingNumber), cancellationToken);
                        await unitOfWork.SaveAsync(cancellationToken);
                        model.MsapBillingId = existingDraft.MsapBillingId;
                        return;
                    }
                    string? expectedBirBasic = null;
                    string? expectedBirBaf = null;
                    if (!model.IsUndocumented)
                    {
                        expectedBirBasic = await unitOfWork.Billing.GetSuggestedBirBillingNumberAsync(company, model.Date.Year, cancellationToken);
                        if (model.SeparateBaf)
                        {
                            expectedBirBaf = unitOfWork.Billing.IncrementBillingSeries(expectedBirBasic);
                        }
                    }
                    foreach (var bill in prepared.Data)
                    {
                        await unitOfWork.Billing.AddAsync(bill, cancellationToken);
                    }
                    foreach (var ticket in model.PaidDispatchTickets!)
                    {
                        ticket.Billing = model;
                    }
                    await unitOfWork.SaveAsync(cancellationToken);
                    var defaultTerms = (model.Principal?.Terms ?? model.Customer?.CustomerTerms)?.Trim();
                    if (string.IsNullOrWhiteSpace(defaultTerms))
                    {
                        defaultTerms = "COD";
                    }
                    foreach (var bill in prepared.Data)
                    {
                        var expectedNumber = bill.BasicBillingId.HasValue ? expectedBirBaf : expectedBirBasic;
                        var isSeriesOverride = !model.IsUndocumented
                            && !string.IsNullOrWhiteSpace(expectedNumber)
                            && !string.Equals(bill.MsapBillingNumber, expectedNumber, StringComparison.OrdinalIgnoreCase);
                        var isTermsOverride = !string.Equals(bill.Terms, defaultTerms, StringComparison.OrdinalIgnoreCase);
                        var overrideNote = isSeriesOverride
                            ? $" [Series override: expected {expectedNumber}, prepared {bill.MsapBillingNumber}]"
                            : "";
                        if (isTermsOverride)
                        {
                            overrideNote += $" [Terms override: default {defaultTerms}, prepared {bill.Terms}]";
                        }
                        if (isSeriesOverride || isTermsOverride)
                        {
                            var changes = new List<MsapFieldChange>();
                            var reasonParts = new List<string>();
                            if (isSeriesOverride)
                            {
                                changes.Add(new MsapFieldChange
                                {
                                    Field = nameof(Billing.MsapBillingNumber),
                                    Label = "Billing Number (Series Override)",
                                    Before = $"Expected {expectedNumber}",
                                    After = bill.MsapBillingNumber
                                });
                                reasonParts.Add($"BIR invoice series override (expected {expectedNumber}, prepared {bill.MsapBillingNumber})");
                            }
                            if (isTermsOverride)
                            {
                                changes.Add(new MsapFieldChange
                                {
                                    Field = nameof(Billing.Terms),
                                    Label = "Payment Terms",
                                    Before = defaultTerms,
                                    After = bill.Terms
                                });
                                reasonParts.Add($"Payment terms override (default {defaultTerms}, prepared {bill.Terms})");
                            }
                            await unitOfWork.MsapAdjustmentLog.AddAsync(new MsapAdjustmentLog
                            {
                                DocumentType = "Billing",
                                RecordId = bill.MsapBillingId,
                                ReferenceNumber = bill.MsapBillingNumber,
                                Reason = string.Join("; ", reasonParts),
                                ChangesJson = System.Text.Json.JsonSerializer.Serialize(changes),
                                EditedBy = username,
                                EditedDate = DateTimeHelper.GetCurrentPhilippineTime()
                            }, cancellationToken);
                        }
                        await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username,
                            $"Created Billing #{bill.MsapBillingNumber}" + (model.SeparateBaf ? " (separate Basic/BAF preparation)" : "")
                            + $". COS discount: {model.CosDiscountPercent}; skipped: {model.SkipCosDiscount}{sbmaSuffix}.{overrideNote}",
                            "Billing", bill.MsapBillingId, bill.MsapBillingNumber), cancellationToken);
                    }
                    await unitOfWork.SaveAsync(cancellationToken);
                }, cancellationToken);
                return ServiceResult<int>.Success(model.MsapBillingId,
                    model.SeparateBaf ? $"Created Basic #{model.MsapBillingNumber} and BAF #{model.BafBillingNumber}." : "Billing saved for reviewing.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to create billing");
                return ServiceResult<int>.Failure(ExceptionHelper.GetErrorMessage(ex));
            }
        }

        public async Task<ServiceResult<List<Billing>>> PrepareBillingAsync(Billing model, string username, string company, CancellationToken cancellationToken)
        {
            if (model.Date == default || model.CustomerOrderSlipId is not > 0)
            {
                return ServiceResult<List<Billing>>.Failure("Billing date and COS are required.");
            }
            var existingDraft = await unitOfWork.Billing.GetAsync(
                b => b.CustomerOrderSlipId == model.CustomerOrderSlipId.Value && b.Status == MsapConstants.BillingStatus.ForPosting && b.BasicBillingId == null,
                cancellationToken);
            if (existingDraft != null)
            {
                model.SeparateBaf = existingDraft.BafBilling != null;
            }
            var isAuthorizedRevision = existingDraft != null
                && (existingDraft.UnpostedDate.HasValue || existingDraft.PeriodStatus is MsapPeriodStatus.Final or MsapPeriodStatus.Adjusted);
            var isSameDraftMonth = existingDraft != null
                && model.Date.Year == existingDraft.Date.Year
                && model.Date.Month == existingDraft.Date.Month;
            if (!isAuthorizedRevision || !isSameDraftMonth)
            {
                var guard = await GuardClosedPeriodAsync(model.Date, cancellationToken);
                if (guard != null)
                {
                    return ServiceResult<List<Billing>>.Failure(guard.Message!);
                }
            }
            var job = await unitOfWork.CustomerOrderSlip.GetCustomerOrderSlipWithDetailsAsync(model.CustomerOrderSlipId.Value, cancellationToken);
            if (job == null || job.CustomerId != model.CustomerId)
            {
                return ServiceResult<List<Billing>>.Failure("The selected COS does not belong to this customer.");
            }
            var customer = await unitOfWork.Customer.GetAsync(c => c.CustomerId == job.CustomerId, cancellationToken);
            if (customer == null || !customer.IsActive || customer.Company != company)
            {
                return ServiceResult<List<Billing>>.Failure("The customer is unavailable for this company.");
            }
            string? blocker = await JobProgressCalculator.GetBlockerAsync(unitOfWork, job.CustomerOrderSlipId, JobProgressCalculator.BillingStage, cancellationToken);
            if (blocker != null)
            {
                return ServiceResult<List<Billing>>.Failure(blocker);
            }
            var tickets = job.DispatchTickets.Where(t => t.Status != MsapConstants.DispatchTicketStatus.Deleted).ToList();
            if (tickets.Count == 0 || tickets.Any(t => t.CustomerId != customer.CustomerId
                || (t.BillingId.HasValue && t.BillingId != existingDraft?.MsapBillingId)
                || t.Status != MsapConstants.DispatchTicketStatus.ForBilling))
            {
                return ServiceResult<List<Billing>>.Failure("All COS tickets must be ready and unbilled. Partial billing is not allowed.");
            }
            model.Principal = null;
            if (model.BilledTo == "PRINCIPAL")
            {
                model.Principal = await unitOfWork.Principal.GetAsync(p => p.PrincipalId == model.PrincipalId && p.CustomerId == customer.CustomerId && p.IsActive, cancellationToken);
                if (model.Principal == null)
                {
                    return ServiceResult<List<Billing>>.Failure("Select an active principal belonging to the service customer.");
                }
            }
            else
            {
                model.BilledTo = "LOCAL";
                model.PrincipalId = null;
            }
            if (model.IsUndocumented && (existingDraft == null || string.IsNullOrWhiteSpace(model.MsapBillingNumber)))
            {
                model.MsapBillingNumber = await unitOfWork.Billing.GenerateBillingNumber(model.Date.Year, cancellationToken);
            }
            else if (!model.IsUndocumented && string.IsNullOrWhiteSpace(model.MsapBillingNumber))
            {
                model.MsapBillingNumber = await unitOfWork.Billing.GetSuggestedBirBillingNumberAsync(company, model.Date.Year, cancellationToken);
            }
            string basicNumber = model.MsapBillingNumber?.Trim() ?? "";
            string bafNumber = model.BafBillingNumber?.Trim() ?? "";
            if (model.IsUndocumented && model.SeparateBaf)
            {
                if (!int.TryParse(basicNumber.AsSpan(1), out int sequence))
                {
                    return ServiceResult<List<Billing>>.Failure("Unable to generate the separate BAF billing number.");
                }
                bafNumber = $"B{sequence + 1:D6}";
            }
            else if (!model.IsUndocumented && model.SeparateBaf && string.IsNullOrWhiteSpace(bafNumber))
            {
                bafNumber = unitOfWork.Billing.IncrementBillingSeries(basicNumber);
            }
            if (basicNumber.Length is 0 or > 10 || (model.SeparateBaf && (bafNumber.Length is 0 or > 10)))
            {
                return ServiceResult<List<Billing>>.Failure("Each billing number must contain 1 to 10 characters.");
            }
            if (model.SeparateBaf && string.Equals(basicNumber, bafNumber, StringComparison.OrdinalIgnoreCase))
            {
                return ServiceResult<List<Billing>>.Failure("Basic and BAF billing numbers must be different.");
            }
            int? ignoreBasicId = existingDraft?.MsapBillingId;
            int? ignoreBafId = existingDraft?.BafBilling?.MsapBillingId;
            var duplicate = await unitOfWork.Billing.GetAsync(b => b.Company == company && b.Year == model.Date.Year
                && b.MsapBillingId != ignoreBasicId && b.MsapBillingId != ignoreBafId
                && (b.MsapBillingNumber == basicNumber || (model.SeparateBaf && b.MsapBillingNumber == bafNumber)), cancellationToken);
            if (duplicate != null && existingDraft == null && !model.IsUndocumented)
            {
                var suggestedBasic = model.SuggestedBirNumber?.Trim();
                var suggestedBaf = !string.IsNullOrWhiteSpace(suggestedBasic)
                    ? unitOfWork.Billing.IncrementBillingSeries(suggestedBasic)
                    : null;
                var usedAutoSuggestedBasic = !string.IsNullOrWhiteSpace(suggestedBasic)
                    && string.Equals(basicNumber, suggestedBasic, StringComparison.OrdinalIgnoreCase);
                var usedAutoSuggestedBaf = !model.SeparateBaf
                    || string.IsNullOrWhiteSpace(model.BafBillingNumber)
                    || (!string.IsNullOrWhiteSpace(suggestedBaf)
                        && string.Equals(bafNumber, suggestedBaf, StringComparison.OrdinalIgnoreCase));
                if (usedAutoSuggestedBasic && usedAutoSuggestedBaf)
                {
                    basicNumber = await unitOfWork.Billing.GetSuggestedBirBillingNumberAsync(company, model.Date.Year, cancellationToken);
                    model.MsapBillingNumber = basicNumber;
                    if (model.SeparateBaf)
                    {
                        bafNumber = unitOfWork.Billing.IncrementBillingSeries(basicNumber);
                        model.BafBillingNumber = bafNumber;
                    }
                    duplicate = await unitOfWork.Billing.GetAsync(b => b.Company == company && b.Year == model.Date.Year
                        && b.MsapBillingId != ignoreBasicId && b.MsapBillingId != ignoreBafId
                        && (b.MsapBillingNumber == basicNumber || (model.SeparateBaf && b.MsapBillingNumber == bafNumber)), cancellationToken);
                }
            }
            if (duplicate != null)
            {
                return ServiceResult<List<Billing>>.Failure($"Billing number '{duplicate.MsapBillingNumber}' is already used for this year and company.");
            }
            if (model.CosDiscountPercent is < 0 or > 100)
            {
                return ServiceResult<List<Billing>>.Failure("COS discount must be between 0% and 100%.");
            }
            var schedule = await unitOfWork.VesselSchedule.GetAsync(s => s.CustomerOrderSlipId == job.CustomerOrderSlipId, cancellationToken);
            if (schedule == null && (model.CosDiscountPercent.HasValue || model.SbmaEnabled.HasValue))
            {
                return ServiceResult<List<Billing>>.Failure("Commercial settings require a linked schedule.");
            }
            var canOverrideCommercial = existingDraft != null
                && (existingDraft.RejectedAt.HasValue || existingDraft.UnpostedDate.HasValue);
            decimal scheduleEffectiveDiscount = schedule == null || schedule.SkipCosDiscount ? 0m : (schedule.CosDiscountPercent ?? 0m);
            decimal modelEffectiveDiscount = model.SkipCosDiscount ? 0m : (model.CosDiscountPercent ?? 0m);
            bool discountChanged = schedule != null && model.CosDiscountPercent.HasValue && modelEffectiveDiscount != scheduleEffectiveDiscount;
            if (schedule != null && (discountChanged || (model.SbmaEnabled.HasValue && model.SbmaEnabled != schedule.SbmaEnabled)))
            {
                if (discountChanged && !canOverrideCommercial)
                {
                    return ServiceResult<List<Billing>>.Failure("Discount overrides require a Reviewer or Approver revision request. Use Adjust Billing after rejection.");
                }
                if (!isAuthorizedRevision)
                {
                    foreach (var period in tickets.Select(t => t.Date).Distinct())
                    {
                        if (await unitOfWork.PostedPeriod.IsMonthClosedAsync(period.Year, period.Month, cancellationToken))
                        {
                            return ServiceResult<List<Billing>>.Failure("Cannot change commercial settings for tickets in a closed period.");
                        }
                    }
                }
                if (discountChanged)
                {
                    schedule.CosDiscountPercent = model.CosDiscountPercent;
                    schedule.SkipCosDiscount = model.SkipCosDiscount;
                }
                foreach (var ticket in tickets)
                {
                    ScheduledTicketCharges.ApplyDiscount(ticket, scheduleEffectiveDiscount == modelEffectiveDiscount ? scheduleEffectiveDiscount : modelEffectiveDiscount, model.DiscountOnTariff, model.DiscountOnBaf);
                }
                if (model.SbmaEnabled.HasValue)
                {
                    schedule.SbmaEnabled = model.SbmaEnabled.Value;
                    SbmaShareCalculator.Apply(tickets, schedule.SbmaEnabled);
                }
            }
            if (schedule != null && model.TicketBasisOverrides.Count > 0)
            {
                var basisLookup = model.TicketBasisOverrides
                    .GroupBy(b => b.DispatchTicketId)
                    .ToDictionary(g => g.Key, g => g.Last());
                var anyBasisChanged = false;
                var effectivePct = model.CosDiscountPercent.HasValue ? modelEffectiveDiscount : scheduleEffectiveDiscount;

                foreach (var ticket in tickets)
                {
                    if (!basisLookup.TryGetValue(ticket.DispatchTicketId, out var basisInput))
                    {
                        continue;
                    }

                    if (ApplyTicketBasisChange(ticket, basisInput.DispatchChargeType, basisInput.BAFChargeType, "Basic Basis", model.PendingBasisDiffs))
                    {
                        anyBasisChanged = true;
                        ScheduledTicketCharges.ApplyDiscount(ticket, effectivePct, model.DiscountOnTariff, model.DiscountOnBaf);
                    }
                }

                if (anyBasisChanged)
                {
                    if (!isAuthorizedRevision)
                    {
                        foreach (var period in tickets.Select(t => t.Date).Distinct())
                        {
                            if (await unitOfWork.PostedPeriod.IsMonthClosedAsync(period.Year, period.Month, cancellationToken))
                            {
                                return ServiceResult<List<Billing>>.Failure("Cannot change billing basis for tickets in a closed period.");
                            }
                        }
                    }

                    SbmaShareCalculator.Apply(tickets, model.SbmaEnabled ?? schedule.SbmaEnabled);
                }
            }
            model.MsapBillingNumber = basicNumber;
            model.BafBillingNumber = bafNumber;
            model.Customer = customer;
            model.VesselId = job.VesselId;
            model.Vessel = job.Vessel;
            model.PortId = job.PortId;
            model.Port = job.Port;
            model.TerminalId = job.TerminalId;
            model.Terminal = job.Terminal;
            model.VoyageNumber = job.VoyageNumber;
            model.COSNumber = job.CustomerOrderSlipNumber;
            ApplyCustomerTaxSettings(model);
            if (string.IsNullOrWhiteSpace(model.Terms))
            {
                model.Terms = (model.Principal?.Terms ?? customer.CustomerTerms) ?? "COD";
            }
            model.Terms = model.Terms.Trim();
            model.Remarks = model.Remarks?.Trim();
            model.DueDate = await unitOfWork.Terms.ComputeDueDateAsync(model.Terms, model.Date, cancellationToken);
            model.Year = model.Date.Year;
            model.Company = company;
            model.Status = MsapConstants.BillingStatus.ForPosting;
            model.CreatedBy = username;
            model.CreatedDate = DateTimeHelper.GetCurrentPhilippineTime();
            model.PaidDispatchTickets = tickets;
            model.UniqueTugboats = tickets.Select(t => t.Tugboat.TugboatName).Distinct().ToList();
            model.IsPrincipal = model.PrincipalId.HasValue;
            var statements = new List<Billing> { model };
            if (model.SeparateBaf)
            {
                model.BafBilling = new Billing
                {
                    BasicBilling = model,
                    MsapBillingNumber = bafNumber,
                    Date = model.Date,
                    DueDate = model.DueDate,
                    Terms = model.Terms,
                    Remarks = model.Remarks,
                    Year = model.Year,
                    CustomerId = model.CustomerId,
                    Customer = customer,
                    PrincipalId = model.PrincipalId,
                    Principal = model.Principal,
                    IsPrincipal = model.IsPrincipal,
                    BilledTo = model.BilledTo,
                    VesselId = model.VesselId,
                    Vessel = model.Vessel,
                    PortId = model.PortId,
                    Port = model.Port,
                    TerminalId = model.TerminalId,
                    Terminal = model.Terminal,
                    VoyageNumber = model.VoyageNumber,
                    COSNumber = model.COSNumber,
                    CustomerOrderSlipId = model.CustomerOrderSlipId,
                    IsVatable = model.IsVatable,
                    IsVatInclusive = model.IsVatInclusive,
                    PrintWht = model.PrintWht,
                    PrintDiscount = model.PrintDiscount,
                    IsUndocumented = model.IsUndocumented,
                    DiscountOnTariff = model.DiscountOnTariff,
                    DiscountOnBaf = model.DiscountOnBaf,
                    Company = company,
                    Status = model.Status,
                    CreatedBy = username,
                    CreatedDate = model.CreatedDate,
                    PaidDispatchTickets = tickets,
                    UniqueTugboats = model.UniqueTugboats
                };
                statements.Add(model.BafBilling);
            }
            ApplyBillingTotals(model, model.BafBilling, tickets);
            await ApplyBillingCommissionsAsync(model, tickets, cancellationToken);
            foreach (var statement in statements)
            {
                unitOfWork.Billing.ProcessAddress(statement, cancellationToken);
            }
            return ServiceResult<List<Billing>>.Success(statements);
        }

        private sealed record CommissionOverride(string? Mode, string? Basis, decimal Rate);

        private static bool IsWateringOrPerTon(DispatchTicket ticket)
        {
            return MsapConstants.IsWateringService(ticket.Service?.ServiceNumber)
                || string.Equals(ticket.DispatchChargeType, "Per ton", StringComparison.Ordinal);
        }

        private static bool ApplyTicketBasisChange(
            DispatchTicket ticket,
            string? dispatchChargeType,
            string? bafChargeType,
            string dispatchLabelSuffix,
            List<MsapFieldChange> fieldDiffs)
        {
            if (IsWateringOrPerTon(ticket))
            {
                return false;
            }

            var newDispatchType = dispatchChargeType == "Per move" ? "Per move" : "Per hour";
            var newBafType = bafChargeType is "Per move" or "Lumpsum" or "Industry"
                ? bafChargeType
                : "Per hour";
            var changed = false;

            if (!string.Equals(ticket.DispatchChargeType, newDispatchType, StringComparison.Ordinal))
            {
                fieldDiffs.Add(new MsapFieldChange
                {
                    Field = $"Ticket_{ticket.DispatchTicketId}_DispatchBasis",
                    Label = $"{ticket.DispatchNumber} {dispatchLabelSuffix}",
                    Before = ticket.DispatchChargeType ?? "Per hour",
                    After = newDispatchType
                });
                ticket.DispatchChargeType = newDispatchType;
                changed = true;
            }

            if (!string.Equals(ticket.BAFChargeType, newBafType, StringComparison.Ordinal))
            {
                fieldDiffs.Add(new MsapFieldChange
                {
                    Field = $"Ticket_{ticket.DispatchTicketId}_BafBasis",
                    Label = $"{ticket.DispatchNumber} BAF Basis",
                    Before = ticket.BAFChargeType ?? "Per hour",
                    After = newBafType
                });
                ticket.BAFChargeType = newBafType;
                changed = true;
            }

            return changed;
        }

        private static decimal ApplyVatBasis(decimal amount, bool isVatable, bool isVatInclusive)
        {
            return isVatable && !isVatInclusive
                ? Math.Round(amount * VatMultiplier, 2)
                : amount;
        }

        private static void ApplyBillingTotals(Billing primaryBill, Billing? bafBill, IReadOnlyList<DispatchTicket> tickets)
        {
            var rawDispatch = tickets.Sum(t => t.DispatchNetRevenue);
            var rawBaf = tickets.Sum(t => t.BAFNetRevenue);
            var rawTariffDiscount = tickets.Sum(t => t.DispatchBillingAmount - t.DispatchNetRevenue);
            var rawBafDiscount = tickets.Sum(t => t.BAFBillingAmount - t.BAFNetRevenue);

            if (bafBill != null)
            {
                primaryBill.DispatchAmount = ApplyVatBasis(rawDispatch, primaryBill.IsVatable, primaryBill.IsVatInclusive);
                primaryBill.BAFAmount = 0m;
                primaryBill.Discount = ApplyVatBasis(rawTariffDiscount, primaryBill.IsVatable, primaryBill.IsVatInclusive);
                primaryBill.Amount = primaryBill.Balance = primaryBill.DispatchAmount;

                bafBill.DispatchAmount = 0m;
                bafBill.BAFAmount = ApplyVatBasis(rawBaf, bafBill.IsVatable, bafBill.IsVatInclusive);
                bafBill.Discount = ApplyVatBasis(rawBafDiscount, bafBill.IsVatable, bafBill.IsVatInclusive);
                bafBill.Amount = bafBill.Balance = bafBill.BAFAmount;
            }
            else
            {
                var totalAmount = ApplyVatBasis(rawDispatch + rawBaf, primaryBill.IsVatable, primaryBill.IsVatInclusive);
                if (rawBaf == 0m)
                {
                    primaryBill.DispatchAmount = totalAmount;
                    primaryBill.BAFAmount = 0m;
                }
                else if (rawDispatch == 0m)
                {
                    primaryBill.DispatchAmount = 0m;
                    primaryBill.BAFAmount = totalAmount;
                }
                else
                {
                    primaryBill.DispatchAmount = ApplyVatBasis(rawDispatch, primaryBill.IsVatable, primaryBill.IsVatInclusive);
                    primaryBill.BAFAmount = totalAmount - primaryBill.DispatchAmount;
                }

                primaryBill.Discount = ApplyVatBasis(rawTariffDiscount + rawBafDiscount, primaryBill.IsVatable, primaryBill.IsVatInclusive);
                primaryBill.Amount = primaryBill.Balance = totalAmount;
            }
        }

        private static string? ValidateCommissionOverride(string label, int? representativeId, string? mode, string? basis, decimal rate)
        {
            if (!representativeId.HasValue)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(mode)
                && !string.Equals(mode, CommissionCalculator.ModePercentage, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(mode, CommissionCalculator.ModeFlat, StringComparison.OrdinalIgnoreCase))
            {
                return $"{label} mode must be Percentage or Flat.";
            }

            if (!string.IsNullOrWhiteSpace(basis)
                && basis is not (CommissionCalculator.BaseNetOfDiscount
                    or CommissionCalculator.BaseNetOfVat
                    or CommissionCalculator.BaseGross
                    or CommissionCalculator.BaseBasicOnly
                    or CommissionCalculator.BaseBafOnly))
            {
                return $"{label} calculation base is invalid.";
            }

            if (rate < 0m)
            {
                return $"{label} rate cannot be negative.";
            }

            var isFlat = string.Equals(mode, CommissionCalculator.ModeFlat, StringComparison.OrdinalIgnoreCase);
            if (!isFlat && rate > 100m)
            {
                return $"{label} percentage rate must be between 0% and 100%.";
            }

            return null;
        }

        private async Task ApplyBillingCommissionsAsync(
            Billing model,
            IReadOnlyList<DispatchTicket> tickets,
            CancellationToken cancellationToken,
            CommissionOverride? agencyOverride = null,
            CommissionOverride? agentOverride = null,
            List<MsapFieldChange>? fieldDiffs = null,
            bool rejectInvalidRepresentative = false)
        {
            var basicGross = tickets.Sum(t => t.DispatchBillingAmount);
            var bafGross = tickets.Sum(t => t.BAFBillingAmount);
            var netOfDiscount = tickets.Sum(t => t.DispatchNetRevenue + t.BAFNetRevenue);

            var prevIncName = model.AgencyIncentiveName ?? "None";
            var prevIncAmount = model.AgencyIncentiveAmount;
            if (model.AgencyIncentiveRepresentativeId.HasValue)
            {
                var rep = await unitOfWork.Representative.GetAsync(
                    r => r.RepresentativeId == model.AgencyIncentiveRepresentativeId.Value && r.IsActive,
                    cancellationToken);
                if (rep != null && rep.Category == CommissionCalculator.CategoryAgencyIncentive)
                {
                    var mode = !string.IsNullOrWhiteSpace(agencyOverride?.Mode) ? agencyOverride.Mode : rep.RateMode;
                    var basis = !string.IsNullOrWhiteSpace(agencyOverride?.Basis) ? agencyOverride.Basis : rep.CalculationBase;
                    var rate = agencyOverride != null ? agencyOverride.Rate : rep.RateValue;
                    var rateError = ValidateCommissionOverride("Agency Incentive", rep.RepresentativeId, mode, basis, rate);
                    if (rateError != null)
                    {
                        throw new InvalidOperationException(rateError);
                    }

                    model.AgencyIncentiveRepresentativeId = rep.RepresentativeId;
                    model.AgencyIncentiveName = rep.RepresentativeName;
                    model.AgencyIncentiveMode = mode;
                    model.AgencyIncentiveBase = basis;
                    model.AgencyIncentiveRate = rate;
                    model.AgencyIncentiveAmount = CommissionCalculator.ComputeAmount(
                        mode, basis, rate, basicGross, bafGross, netOfDiscount, model.IsVatable, model.IsVatInclusive);
                }
                else if (rejectInvalidRepresentative)
                {
                    throw new InvalidOperationException("Selected Agency Incentive representative is inactive or invalid.");
                }
                else
                {
                    ClearAgencyIncentive(model);
                }
            }
            else
            {
                ClearAgencyIncentive(model);
            }

            if (fieldDiffs != null)
            {
                var newIncName = model.AgencyIncentiveName ?? "None";
                if (prevIncName != newIncName)
                {
                    fieldDiffs.Add(new MsapFieldChange { Field = "AgencyIncentiveName", Label = "Agency Incentive Representative", Before = prevIncName, After = newIncName });
                }
                if (prevIncAmount != model.AgencyIncentiveAmount)
                {
                    fieldDiffs.Add(new MsapFieldChange { Field = "AgencyIncentiveAmount", Label = "Agency Incentive Amount", Before = prevIncAmount.ToString("N2"), After = model.AgencyIncentiveAmount.ToString("N2") });
                }
            }

            var prevComName = model.AgentCommissionName ?? "None";
            var prevComAmount = model.AgentCommissionAmount;
            if (model.AgentCommissionRepresentativeId.HasValue)
            {
                var rep = await unitOfWork.Representative.GetAsync(
                    r => r.RepresentativeId == model.AgentCommissionRepresentativeId.Value && r.IsActive,
                    cancellationToken);
                if (rep != null && rep.Category == CommissionCalculator.CategoryAgentCommission)
                {
                    var mode = !string.IsNullOrWhiteSpace(agentOverride?.Mode) ? agentOverride.Mode : rep.RateMode;
                    var basis = !string.IsNullOrWhiteSpace(agentOverride?.Basis) ? agentOverride.Basis : rep.CalculationBase;
                    var rate = agentOverride != null ? agentOverride.Rate : rep.RateValue;
                    var rateError = ValidateCommissionOverride("Agent Commission", rep.RepresentativeId, mode, basis, rate);
                    if (rateError != null)
                    {
                        throw new InvalidOperationException(rateError);
                    }

                    model.AgentCommissionRepresentativeId = rep.RepresentativeId;
                    model.AgentCommissionName = rep.RepresentativeName;
                    model.AgentCommissionMode = mode;
                    model.AgentCommissionBase = basis;
                    model.AgentCommissionRate = rate;
                    model.AgentCommissionAmount = CommissionCalculator.ComputeAmount(
                        mode, basis, rate, basicGross, bafGross, netOfDiscount, model.IsVatable, model.IsVatInclusive);
                }
                else if (rejectInvalidRepresentative)
                {
                    throw new InvalidOperationException("Selected Agent Commission representative is inactive or invalid.");
                }
                else
                {
                    ClearAgentCommission(model);
                }
            }
            else
            {
                ClearAgentCommission(model);
            }

            if (fieldDiffs != null)
            {
                var newComName = model.AgentCommissionName ?? "None";
                if (prevComName != newComName)
                {
                    fieldDiffs.Add(new MsapFieldChange { Field = "AgentCommissionName", Label = "Agent Commission Representative", Before = prevComName, After = newComName });
                }
                if (prevComAmount != model.AgentCommissionAmount)
                {
                    fieldDiffs.Add(new MsapFieldChange { Field = "AgentCommissionAmount", Label = "Agent Commission Amount", Before = prevComAmount.ToString("N2"), After = model.AgentCommissionAmount.ToString("N2") });
                }
            }

            CommissionCalculator.AllocateAcrossTickets(tickets, model.AgencyIncentiveAmount, model.AgentCommissionAmount);
        }

        private static void ClearAgencyIncentive(Billing model)
        {
            model.AgencyIncentiveRepresentativeId = null;
            model.AgencyIncentiveName = null;
            model.AgencyIncentiveMode = null;
            model.AgencyIncentiveBase = null;
            model.AgencyIncentiveRate = 0m;
            model.AgencyIncentiveAmount = 0m;
        }

        private static void ClearAgentCommission(Billing model)
        {
            model.AgentCommissionRepresentativeId = null;
            model.AgentCommissionName = null;
            model.AgentCommissionMode = null;
            model.AgentCommissionBase = null;
            model.AgentCommissionRate = 0m;
            model.AgentCommissionAmount = 0m;
        }

        public static void ApplyCustomerTaxSettings(Billing model)
        {
            if (model.HasTaxSettingsInput)
            {
                if (!model.IsVatable)
                {
                    model.IsVatInclusive = model.Customer.IsVatInclusive;
                }
                return;
            }

            model.IsVatable = model.Customer.VatType == MsapConstants.VatType_Vatable;
            model.IsVatInclusive = model.Customer.IsVatInclusive;
            model.PrintWht = model.Customer.WithHoldingTax;
            model.PrintDiscount = model.Customer.PrintDiscount;
        }

        public async Task<ServiceResult> ReviewBillingAsync(int id, int reviewedRevision, string username, string reviewerUserId, CancellationToken cancellationToken)
        {
            try
            {
                var billing = await unitOfWork.Billing.GetAsync(b => b.MsapBillingId == id, cancellationToken);
                if (billing == null)
                {
                    return ServiceResult.Failure("Billing not found.", ServiceResultStatus.NotFound);
                }

                if (!IsReopenedOrFinalized(billing))
                {
                    var guard = await GuardClosedPeriodAsync(billing.Date, cancellationToken);
                    if (guard != null)
                    {
                        return guard;
                    }
                }

                await unitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    _ = await unitOfWork.Billing.GetForUpdateAsync(billing.MsapBillingId, cancellationToken)
                        ?? throw new InvalidOperationException("This billing preparation no longer exists.");

                    var lockedGuard = IsReopenedOrFinalized(billing)
                        ? null
                        : await GuardClosedPeriodAsync(billing.Date, cancellationToken);
                    if (lockedGuard != null)
                    {
                        throw new InvalidOperationException(lockedGuard.Message);
                    }

                    if (string.IsNullOrEmpty(reviewerUserId) || !await accessControl.HasAccessAsync(reviewerUserId, ProcedureEnum.ReviewBilling))
                    {
                        throw new InvalidOperationException("You do not have permission to review prepared billings.");
                    }
                    if (billing.Revision != reviewedRevision)
                    {
                        throw new InvalidOperationException("This bill changed. Refresh and review the current revision before endorsing.");
                    }
                    if (billing.Status != MsapConstants.BillingStatus.ForPosting)
                    {
                        throw new InvalidOperationException($"Billing #{billing.MsapBillingNumber} is already {billing.Status}.");
                    }

                    string? blocker = await JobProgressCalculator.GetBillingBlockerAsync(unitOfWork, billing, JobProgressCalculator.PostingStage, cancellationToken);
                    if (blocker != null)
                    {
                        throw new InvalidOperationException(blocker);
                    }

                    DateTime reviewedAt = DateTimeHelper.GetCurrentPhilippineTime();
                    billing.ReviewedRevision = billing.Revision;
                    billing.ReviewedByUserId = reviewerUserId;
                    billing.ReviewedAt = reviewedAt;
                    billing.Status = MsapConstants.BillingStatus.Reviewed;

                    await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username, $"Reviewed and endorsed billing #{billing.MsapBillingNumber} (rev {billing.Revision}) for final approval.", "Billing", billing.MsapBillingId, billing.MsapBillingNumber)
                    {
                        UserId = reviewerUserId,
                        ActorName = username
                    }, cancellationToken);
                    await unitOfWork.SaveAsync(cancellationToken);
                }, cancellationToken);

                return ServiceResult.Success($"Billing #{billing.MsapBillingNumber} endorsed for final approval.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to review billing {Id}", id);
                return ServiceResult.Failure(ExceptionHelper.GetErrorMessage(ex));
            }
        }

        public async Task<ServiceResult> RejectBillingAsync(int id, string reason, string username, string actorUserId, CancellationToken cancellationToken)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 5 || reason.Trim().Length > 500)
                {
                    return ServiceResult.Failure("Please provide a valid rejection reason (5 to 500 characters).", ServiceResultStatus.ValidationError);
                }

                var billing = await unitOfWork.Billing.GetAsync(b => b.MsapBillingId == id, cancellationToken);
                if (billing == null)
                {
                    return ServiceResult.Failure("Billing not found.", ServiceResultStatus.NotFound);
                }

                var isUnapprovedClosedReviewed = billing.Status == MsapConstants.BillingStatus.Reviewed && !billing.ApprovedAt.HasValue;
                if (!IsReopenedOrFinalized(billing) && !isUnapprovedClosedReviewed)
                {
                    var guard = await GuardClosedPeriodAsync(billing.Date, cancellationToken);
                    if (guard != null)
                    {
                        return guard;
                    }
                }

                await unitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    var related = billing.BasicBilling ?? billing.BafBilling;
                    foreach (int billingId in new[] { billing.MsapBillingId, related?.MsapBillingId ?? billing.MsapBillingId }.Distinct().OrderBy(v => v))
                    {
                        _ = await unitOfWork.Billing.GetForUpdateAsync(billingId, cancellationToken)
                            ?? throw new InvalidOperationException("This billing preparation no longer exists.");
                    }

                    var lockedGuard = IsReopenedOrFinalized(billing) || (billing.Status == MsapConstants.BillingStatus.Reviewed && !billing.ApprovedAt.HasValue)
                        ? null
                        : await GuardClosedPeriodAsync(billing.Date, cancellationToken);
                    if (lockedGuard != null)
                    {
                        throw new InvalidOperationException(lockedGuard.Message);
                    }

                    bool canReview = !string.IsNullOrEmpty(actorUserId) && await accessControl.HasAccessAsync(actorUserId, ProcedureEnum.ReviewBilling);
                    bool canApprove = !string.IsNullOrEmpty(actorUserId) && await accessControl.HasAccessAsync(actorUserId, ProcedureEnum.ApproveFinalBilling);

                    if (billing.Status == MsapConstants.BillingStatus.ForPosting && !canReview)
                    {
                        throw new InvalidOperationException("You do not have permission to reject billings at the Reviewer stage.");
                    }
                    if (billing.Status == MsapConstants.BillingStatus.Reviewed && !canApprove && !canReview)
                    {
                        throw new InvalidOperationException("You do not have permission to reject billings at the Approver stage.");
                    }
                    if (billing.Status is not (MsapConstants.BillingStatus.ForPosting or MsapConstants.BillingStatus.Reviewed))
                    {
                        throw new InvalidOperationException($"Cannot reject billing #{billing.MsapBillingNumber} because its status is {billing.Status}.");
                    }

                    DateTime rejectedAt = DateTimeHelper.GetCurrentPhilippineTime();
                    string stage = billing.Status == MsapConstants.BillingStatus.Reviewed ? "Approver" : "Reviewer";
                    var targetBills = new[] { billing, related }.Where(b => b != null).Distinct().ToList();

                    foreach (var bill in targetBills)
                    {
                        if (bill!.Status is MsapConstants.BillingStatus.ForCollection or MsapConstants.BillingStatus.Collected)
                        {
                            continue;
                        }
                        bill.Revision += 1;
                        bill.Status = MsapConstants.BillingStatus.ForPosting;
                        bill.ReviewedRevision = null;
                        bill.ReviewedByUserId = null;
                        bill.ReviewedAt = null;
                        bill.ApprovedRevision = null;
                        bill.ApprovedByUserId = null;
                        bill.ApprovedAt = null;
                        bill.RejectedByUserId = actorUserId;
                        bill.RejectedAt = rejectedAt;
                        bill.RejectionReason = reason.Trim();

                        await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username, $"{stage} rejected billing #{bill.MsapBillingNumber} (rev {bill.Revision}). Reason: {reason.Trim()}", "Billing", bill.MsapBillingId, bill.MsapBillingNumber)
                        {
                            UserId = actorUserId,
                            ActorName = username
                        }, cancellationToken);
                    }

                    await unitOfWork.SaveAsync(cancellationToken);
                }, cancellationToken);

                return ServiceResult.Success($"Billing #{billing.MsapBillingNumber} returned to Encoder for revision.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to reject billing {Id}", id);
                return ServiceResult.Failure(ExceptionHelper.GetErrorMessage(ex));
            }
        }

        public async Task<ServiceResult> AdjustBillingAsync(BillingAdjustViewModel model, string username, string userId, CancellationToken cancellationToken)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(model.Reason) || model.Reason.Trim().Length < 5 || model.Reason.Trim().Length > 500)
                {
                    return ServiceResult.Failure("Please provide a justification reason between 5 and 500 characters.", ServiceResultStatus.ValidationError);
                }
                var hasAuthorizationFile = model.AuthorizationFile is { Length: > 0 };
                if (hasAuthorizationFile)
                {
                    if (!await OtherTugChargeService.IsSupportedDocumentAsync(model.AuthorizationFile!, cancellationToken))
                    {
                        return ServiceResult.Failure("Upload a valid PDF, PNG, or JPEG authorization document of up to 10 MB.", ServiceResultStatus.ValidationError);
                    }
                    if (cloudStorageService == null)
                    {
                        return ServiceResult.Failure("Storage service is not configured for authorization documents.");
                    }
                }

                var billing = await unitOfWork.Billing.GetAsync(b => b.MsapBillingId == model.MsapBillingId, cancellationToken);
                if (billing == null)
                {
                    return ServiceResult.Failure("Billing not found.", ServiceResultStatus.NotFound);
                }
                if (billing.Status != MsapConstants.BillingStatus.ForPosting)
                {
                    return ServiceResult.Failure($"Billing #{billing.MsapBillingNumber} must be in For Posting status to adjust.", ServiceResultStatus.ValidationError);
                }
                if (!billing.RejectedAt.HasValue && !billing.UnpostedDate.HasValue)
                {
                    return ServiceResult.Failure("Adjust Billing is only unlocked after a Reviewer/Approver rejection or Finance Head reopening.", ServiceResultStatus.ValidationError);
                }
                if (!IsReopenedOrFinalized(billing))
                {
                    var guard = await GuardClosedPeriodAsync(billing.Date, cancellationToken);
                    if (guard != null)
                    {
                        return guard;
                    }
                }
                if (model.CosDiscountPercent is < 0 or > 100)
                {
                    return ServiceResult.Failure("Discount must be between 0% and 100%.", ServiceResultStatus.ValidationError);
                }
                var isFlatDiscount = string.Equals(model.DiscountType, "Flat", StringComparison.OrdinalIgnoreCase);
                var normalizedDiscountType = isFlatDiscount ? "Flat" : "Percentage";
                if (isFlatDiscount && (model.FlatDiscountTariff < 0m || model.FlatDiscountBaf < 0m))
                {
                    return ServiceResult.Failure("Flat discount amounts cannot be negative.", ServiceResultStatus.ValidationError);
                }
                if (model.Tickets.Any(t => t.DispatchRate < 0m || t.BAFRate < 0m))
                {
                    return ServiceResult.Failure("Ticket tariff and BAF rates cannot be negative.", ServiceResultStatus.ValidationError);
                }
                var agencyValidationError = ValidateCommissionOverride(
                    "Agency Incentive",
                    model.AgencyIncentiveRepresentativeId,
                    model.AgencyIncentiveMode,
                    model.AgencyIncentiveBase,
                    model.AgencyIncentiveRate);
                if (agencyValidationError != null)
                {
                    return ServiceResult.Failure(agencyValidationError, ServiceResultStatus.ValidationError);
                }
                var agentValidationError = ValidateCommissionOverride(
                    "Agent Commission",
                    model.AgentCommissionRepresentativeId,
                    model.AgentCommissionMode,
                    model.AgentCommissionBase,
                    model.AgentCommissionRate);
                if (agentValidationError != null)
                {
                    return ServiceResult.Failure(agentValidationError, ServiceResultStatus.ValidationError);
                }

                string? uploadedAttachment = null;
                if (hasAuthorizationFile)
                {
                    var extension = Path.GetExtension(model.AuthorizationFile!.FileName).ToLowerInvariant();
                    uploadedAttachment = $"adjustment-auth-{Guid.NewGuid():N}{extension}";
                    await cloudStorageService!.UploadFileAsync(model.AuthorizationFile, uploadedAttachment);
                }

                await unitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    var sourceId = billing.BasicBillingId ?? billing.MsapBillingId;
                    var bafId = billing.BasicBillingId.HasValue ? billing.MsapBillingId : billing.BafBilling?.MsapBillingId;
                    var lockIds = bafId.HasValue && bafId.Value != sourceId
                        ? new[] { sourceId, bafId.Value }.OrderBy(v => v).ToArray()
                        : new[] { sourceId };
                    Billing? primaryBill = null;
                    Billing? bafBill = null;
                    foreach (var lockId in lockIds)
                    {
                        var locked = await unitOfWork.Billing.GetForUpdateAsync(lockId, cancellationToken)
                            ?? throw new InvalidOperationException("Billing not found.");
                        if (lockId == sourceId)
                        {
                            primaryBill = locked;
                        }
                        else
                        {
                            bafBill = locked;
                        }
                    }
                    if (primaryBill == null)
                    {
                        throw new InvalidOperationException("Primary billing not found.");
                    }
                    if (bafBill == null && primaryBill.BafBilling != null)
                    {
                        bafBill = await unitOfWork.Billing.GetForUpdateAsync(primaryBill.BafBilling.MsapBillingId, cancellationToken);
                    }

                    var targetBills = bafBill != null ? new[] { primaryBill, bafBill } : new[] { primaryBill };
                    foreach (var targetBill in targetBills)
                    {
                        if (targetBill.Status != MsapConstants.BillingStatus.ForPosting)
                        {
                            throw new InvalidOperationException($"Billing #{targetBill.MsapBillingNumber} must be in For Posting status to adjust.");
                        }
                        if (targetBill.AmountPaid > 0 || targetBill.IsPaid || targetBill.CollectionId.HasValue)
                        {
                            throw new InvalidOperationException($"Cannot adjust billing #{targetBill.MsapBillingNumber}: collections exist.");
                        }
                    }
                    if (!targetBills.Any(b => b.RejectedAt.HasValue || b.UnpostedDate.HasValue))
                    {
                        throw new InvalidOperationException("Adjust Billing is only unlocked after a Reviewer/Approver rejection or Finance Head reopening.");
                    }

                    var lockedGuard = IsReopenedOrFinalized(primaryBill)
                        ? null
                        : await GuardClosedPeriodAsync(primaryBill.Date, cancellationToken);
                    if (lockedGuard != null)
                    {
                        throw new InvalidOperationException(lockedGuard.Message);
                    }

                    var tickets = (await unitOfWork.DispatchTicket.GetAllAsync(dt => dt.BillingId == sourceId, cancellationToken)).ToList();
                    var schedule = primaryBill.CustomerOrderSlipId.HasValue
                        ? await unitOfWork.VesselSchedule.GetAsync(s => s.CustomerOrderSlipId == primaryBill.CustomerOrderSlipId.Value, cancellationToken)
                        : null;

                    var fieldDiffs = new List<MsapFieldChange>();
                    decimal effectiveDiscount = model.SkipCosDiscount || isFlatDiscount ? 0m : model.CosDiscountPercent;
                    var effectiveFlatTariff = !model.SkipCosDiscount && isFlatDiscount && model.DiscountOnTariff ? Math.Round(model.FlatDiscountTariff, 2) : 0m;
                    var effectiveFlatBaf = !model.SkipCosDiscount && isFlatDiscount && model.DiscountOnBaf ? Math.Round(model.FlatDiscountBaf, 2) : 0m;

                    if (schedule != null && !isFlatDiscount)
                    {
                        decimal prevDiscount = schedule.SkipCosDiscount ? 0m : (schedule.CosDiscountPercent ?? 0m);
                        if (prevDiscount != effectiveDiscount)
                        {
                            fieldDiffs.Add(new MsapFieldChange
                            {
                                Field = "CosDiscountPercent",
                                Label = "Customer Discount %",
                                Before = $"{prevDiscount:N2}%",
                                After = $"{effectiveDiscount:N2}%"
                            });
                        }
                        schedule.CosDiscountPercent = model.CosDiscountPercent;
                        schedule.SkipCosDiscount = model.SkipCosDiscount;
                    }

                    if (!string.Equals(primaryBill.DiscountType, normalizedDiscountType, StringComparison.OrdinalIgnoreCase))
                    {
                        fieldDiffs.Add(new MsapFieldChange
                        {
                            Field = "DiscountType",
                            Label = "Discount Mode",
                            Before = primaryBill.DiscountType,
                            After = normalizedDiscountType
                        });
                    }
                    if (isFlatDiscount && (primaryBill.FlatDiscountTariff != effectiveFlatTariff || primaryBill.FlatDiscountBaf != effectiveFlatBaf))
                    {
                        fieldDiffs.Add(new MsapFieldChange
                        {
                            Field = "FlatDiscount",
                            Label = "Flat Discount (Basic / BAF)",
                            Before = $"₱{primaryBill.FlatDiscountTariff:N2} / ₱{primaryBill.FlatDiscountBaf:N2}",
                            After = $"₱{effectiveFlatTariff:N2} / ₱{effectiveFlatBaf:N2}"
                        });
                    }
                    if (primaryBill.IncludeSubconInDiscount != model.IncludeSubconInDiscount)
                    {
                        fieldDiffs.Add(new MsapFieldChange
                        {
                            Field = "IncludeSubconInDiscount",
                            Label = "Subcon Discount Eligibility",
                            Before = primaryBill.IncludeSubconInDiscount ? "Included" : "Excluded",
                            After = model.IncludeSubconInDiscount ? "Included" : "Excluded"
                        });
                    }

                    if (primaryBill.DiscountOnTariff != model.DiscountOnTariff || primaryBill.DiscountOnBaf != model.DiscountOnBaf)
                    {
                        static string FormatScope(bool onTariff, bool onBaf) => (onTariff, onBaf) switch
                        {
                            (true, true) => "Total (Basic & BAF)",
                            (true, false) => "Basic (Tariff) only",
                            (false, true) => "BAF only",
                            _ => "None"
                        };
                        fieldDiffs.Add(new MsapFieldChange
                        {
                            Field = "DiscountScope",
                            Label = "Discount Scope",
                            Before = FormatScope(primaryBill.DiscountOnTariff, primaryBill.DiscountOnBaf),
                            After = FormatScope(model.DiscountOnTariff, model.DiscountOnBaf)
                        });
                    }
                    primaryBill.DiscountType = normalizedDiscountType;
                    primaryBill.FlatDiscountTariff = effectiveFlatTariff;
                    primaryBill.FlatDiscountBaf = effectiveFlatBaf;
                    primaryBill.IncludeSubconInDiscount = model.IncludeSubconInDiscount;
                    primaryBill.DiscountOnTariff = model.DiscountOnTariff;
                    primaryBill.DiscountOnBaf = model.DiscountOnBaf;
                    if (bafBill != null)
                    {
                        bafBill.DiscountType = normalizedDiscountType;
                        bafBill.FlatDiscountTariff = effectiveFlatTariff;
                        bafBill.FlatDiscountBaf = effectiveFlatBaf;
                        bafBill.IncludeSubconInDiscount = model.IncludeSubconInDiscount;
                        bafBill.DiscountOnTariff = model.DiscountOnTariff;
                        bafBill.DiscountOnBaf = model.DiscountOnBaf;
                    }

                    static bool IsSubconTicket(DispatchTicket t) => t.Tugboat is { IsCompanyOwned: false, TugboatOwnerId: not null };

                    var oldTicketNets = tickets.ToDictionary(t => t.DispatchTicketId, t => t.TotalNetRevenue);

                    foreach (var ticketInput in model.Tickets)
                    {
                        var ticket = tickets.FirstOrDefault(t => t.DispatchTicketId == ticketInput.DispatchTicketId);
                        if (ticket == null)
                        {
                            continue;
                        }

                        ApplyTicketBasisChange(ticket, ticketInput.DispatchChargeType, ticketInput.BAFChargeType, "Dispatch Basis", fieldDiffs);

                        if (ticket.DispatchRate != ticketInput.DispatchRate)
                        {
                            fieldDiffs.Add(new MsapFieldChange { Field = $"Ticket_{ticket.DispatchTicketId}_DispatchRate", Label = $"{ticket.DispatchNumber} Tariff Rate", Before = ticket.DispatchRate.ToString("N2"), After = ticketInput.DispatchRate.ToString("N2") });
                            ticket.IsManualTariffRate = true;
                        }
                        if (ticket.BAFRate != ticketInput.BAFRate)
                        {
                            fieldDiffs.Add(new MsapFieldChange { Field = $"Ticket_{ticket.DispatchTicketId}_BafRate", Label = $"{ticket.DispatchNumber} BAF Rate", Before = ticket.BAFRate.ToString("N2"), After = ticketInput.BAFRate.ToString("N2") });
                            ticket.IsManualBafRate = true;
                        }

                        ticket.DispatchRate = ticketInput.DispatchRate;
                        ticket.BAFRate = ticketInput.BAFRate;
                        ticket.EditedBy = username;
                        ticket.EditedDate = DateTimeHelper.GetCurrentPhilippineTime();

                        if (!isFlatDiscount)
                        {
                            var applyForTicket = model.IncludeSubconInDiscount || !IsSubconTicket(ticket);
                            ScheduledTicketCharges.ApplyDiscount(
                                ticket,
                                applyForTicket ? effectiveDiscount : 0m,
                                applyForTicket && model.DiscountOnTariff,
                                applyForTicket && model.DiscountOnBaf);
                        }
                    }

                    if (isFlatDiscount)
                    {
                        bool IsEligible(DispatchTicket t) => model.IncludeSubconInDiscount || !IsSubconTicket(t);
                        ScheduledTicketCharges.ApplyFlatDiscount(
                            tickets,
                            IsEligible,
                            effectiveFlatTariff,
                            effectiveFlatBaf,
                            model.DiscountOnTariff,
                            model.DiscountOnBaf);
                    }

                    foreach (var ticket in tickets)
                    {
                        if (oldTicketNets.TryGetValue(ticket.DispatchTicketId, out var oldNet) && oldNet != ticket.TotalNetRevenue)
                        {
                            fieldDiffs.Add(new MsapFieldChange
                            {
                                Field = $"Ticket_{ticket.DispatchTicketId}_NetAmount",
                                Label = $"{ticket.DispatchNumber} After Discount",
                                Before = oldNet.ToString("N2"),
                                After = ticket.TotalNetRevenue.ToString("N2")
                            });
                        }
                    }

                    var oldTotal = primaryBill.Amount + (bafBill?.Amount ?? 0m);
                    var oldDispatchAmount = primaryBill.DispatchAmount;
                    var oldBafAmount = primaryBill.BAFAmount + (bafBill?.BAFAmount ?? 0m);
                    var oldDiscountAmount = primaryBill.Discount + (bafBill?.Discount ?? 0m);
                    ApplyBillingTotals(primaryBill, bafBill, tickets);
                    var totalBaf = primaryBill.BAFAmount + (bafBill?.BAFAmount ?? 0m);
                    var newDiscountAmount = primaryBill.Discount + (bafBill?.Discount ?? 0m);
                    if (oldDiscountAmount != newDiscountAmount)
                    {
                        fieldDiffs.Add(new MsapFieldChange { Field = "DiscountAmount", Label = "Total Discount Applied", Before = oldDiscountAmount.ToString("N2"), After = newDiscountAmount.ToString("N2") });
                    }
                    if (oldDispatchAmount != primaryBill.DispatchAmount)
                    {
                        fieldDiffs.Add(new MsapFieldChange { Field = "DispatchAmount", Label = "Basic Charges After Discount", Before = oldDispatchAmount.ToString("N2"), After = primaryBill.DispatchAmount.ToString("N2") });
                    }
                    if (oldBafAmount != totalBaf)
                    {
                        fieldDiffs.Add(new MsapFieldChange { Field = "BAFAmount", Label = "BAF Charges After Discount", Before = oldBafAmount.ToString("N2"), After = totalBaf.ToString("N2") });
                    }
                    var newTotal = primaryBill.Amount + (bafBill?.Amount ?? 0m);
                    if (oldTotal != newTotal)
                    {
                        fieldDiffs.Add(new MsapFieldChange { Field = "Amount", Label = "Total Billing Amount", Before = oldTotal.ToString("N2"), After = newTotal.ToString("N2") });
                    }

                    primaryBill.AgencyIncentiveRepresentativeId = model.AgencyIncentiveRepresentativeId;
                    primaryBill.AgentCommissionRepresentativeId = model.AgentCommissionRepresentativeId;
                    await ApplyBillingCommissionsAsync(
                        primaryBill,
                        tickets,
                        cancellationToken,
                        new CommissionOverride(model.AgencyIncentiveMode, model.AgencyIncentiveBase, model.AgencyIncentiveRate),
                        new CommissionOverride(model.AgentCommissionMode, model.AgentCommissionBase, model.AgentCommissionRate),
                        fieldDiffs,
                        rejectInvalidRepresentative: true);

                    var editedAt = DateTimeHelper.GetCurrentPhilippineTime();
                    foreach (var bill in new[] { primaryBill, bafBill }.Where(b => b != null))
                    {
                        bill!.EditedBy = username;
                        bill.EditedDate = editedAt;
                        bill.AdjustmentAttachmentUrl = uploadedAttachment ?? Billing.PendingAuthorizationAttachment;

                        await unitOfWork.MsapAdjustmentLog.AddAsync(new MsapAdjustmentLog
                        {
                            DocumentType = "Billing",
                            RecordId = bill.MsapBillingId,
                            ReferenceNumber = bill.MsapBillingNumber,
                            Reason = model.Reason.Trim(),
                            AttachmentUrl = uploadedAttachment,
                            ChangesJson = System.Text.Json.JsonSerializer.Serialize(fieldDiffs),
                            EditedBy = username,
                            EditedDate = editedAt
                        }, cancellationToken);

                        var authStatusNote = uploadedAttachment == null ? " [Signed authorization file pending upload]" : string.Empty;
                        await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username, $"Adjusted billing #{bill.MsapBillingNumber} (rev {bill.Revision}). Reason: {model.Reason.Trim()}{authStatusNote}", "Billing", bill.MsapBillingId, bill.MsapBillingNumber)
                        {
                            UserId = userId,
                            ActorName = username
                        }, cancellationToken);
                    }

                    await unitOfWork.SaveAsync(cancellationToken);
                }, cancellationToken);

                return ServiceResult.Success(uploadedAttachment != null
                    ? $"Billing #{billing.MsapBillingNumber} adjusted and ready for Reviewer re-review."
                    : $"Billing #{billing.MsapBillingNumber} adjustment saved. Upload the signed authorization document on Review before final approval.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to adjust billing {Id}", model.MsapBillingId);
                return ServiceResult.Failure(ExceptionHelper.GetErrorMessage(ex));
            }
        }

        public async Task<ServiceResult> UploadAdjustmentAuthorizationAsync(
            int id,
            IFormFile? authorizationFile,
            string username,
            string userId,
            CancellationToken cancellationToken)
        {
            try
            {
                if (authorizationFile is not { Length: > 0 })
                {
                    return ServiceResult.Failure("Please select a signed authorization document (PDF, PNG, or JPEG).", ServiceResultStatus.ValidationError);
                }
                if (!await OtherTugChargeService.IsSupportedDocumentAsync(authorizationFile, cancellationToken))
                {
                    return ServiceResult.Failure("Upload a valid PDF, PNG, or JPEG authorization document of up to 10 MB.", ServiceResultStatus.ValidationError);
                }
                if (cloudStorageService == null)
                {
                    return ServiceResult.Failure("Storage service is not configured for authorization documents.");
                }

                var billing = await unitOfWork.Billing.GetAsync(b => b.MsapBillingId == id, cancellationToken);
                if (billing == null)
                {
                    return ServiceResult.Failure("Billing not found.", ServiceResultStatus.NotFound);
                }
                if (billing.Status is not (MsapConstants.BillingStatus.ForPosting or MsapConstants.BillingStatus.Reviewed))
                {
                    return ServiceResult.Failure($"Cannot attach an adjustment authorization document because Billing #{billing.MsapBillingNumber} is already {billing.Status}.", ServiceResultStatus.ValidationError);
                }

                var extension = Path.GetExtension(authorizationFile.FileName).ToLowerInvariant();
                var uploadedAttachment = $"adjustment-auth-{Guid.NewGuid():N}{extension}";
                await cloudStorageService.UploadFileAsync(authorizationFile, uploadedAttachment);

                await unitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    var sourceId = billing.BasicBillingId ?? billing.MsapBillingId;
                    var bafId = billing.BasicBillingId.HasValue ? billing.MsapBillingId : billing.BafBilling?.MsapBillingId;
                    var lockIds = bafId.HasValue && bafId.Value != sourceId
                        ? new[] { sourceId, bafId.Value }.OrderBy(v => v).ToArray()
                        : new[] { sourceId };

                    Billing? primaryBill = null;
                    Billing? bafBill = null;
                    foreach (var lockId in lockIds)
                    {
                        var locked = await unitOfWork.Billing.GetForUpdateAsync(lockId, cancellationToken)
                            ?? throw new InvalidOperationException("Billing not found.");
                        if (lockId == sourceId)
                        {
                            primaryBill = locked;
                        }
                        else
                        {
                            bafBill = locked;
                        }
                    }

                    if (primaryBill == null)
                    {
                        throw new InvalidOperationException("Primary billing not found.");
                    }
                    if (bafBill == null && primaryBill.BafBilling != null)
                    {
                        bafBill = await unitOfWork.Billing.GetForUpdateAsync(primaryBill.BafBilling.MsapBillingId, cancellationToken);
                    }

                    var targetBills = bafBill != null ? new[] { primaryBill, bafBill } : new[] { primaryBill };
                    foreach (var bill in targetBills)
                    {
                        if (bill.Status is not (MsapConstants.BillingStatus.ForPosting or MsapConstants.BillingStatus.Reviewed))
                        {
                            throw new InvalidOperationException($"Billing #{bill.MsapBillingNumber} is already {bill.Status}.");
                        }

                        bill.AdjustmentAttachmentUrl = uploadedAttachment;

                        var pendingLogs = await unitOfWork.MsapAdjustmentLog.GetAllAsync(
                            a => a.DocumentType == "Billing" && a.RecordId == bill.MsapBillingId && string.IsNullOrEmpty(a.AttachmentUrl),
                            cancellationToken);
                        var latestPendingLog = pendingLogs
                            .OrderByDescending(a => a.EditedDate)
                            .ThenByDescending(a => a.Id)
                            .FirstOrDefault();
                        if (latestPendingLog != null)
                        {
                            latestPendingLog.AttachmentUrl = uploadedAttachment;
                        }

                        await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username, $"Uploaded signed adjustment authorization document for billing #{bill.MsapBillingNumber} (rev {bill.Revision}).", "Billing", bill.MsapBillingId, bill.MsapBillingNumber)
                        {
                            UserId = userId,
                            ActorName = username
                        }, cancellationToken);
                    }

                    await unitOfWork.SaveAsync(cancellationToken);
                }, cancellationToken);

                return ServiceResult.Success($"Signed authorization document uploaded for Billing #{billing.MsapBillingNumber}. Final approval is now unlocked.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to upload adjustment authorization for billing {Id}", id);
                return ServiceResult.Failure(ExceptionHelper.GetErrorMessage(ex));
            }
        }

        public async Task<ServiceResult<BillingAdjustmentAuthorizationFormViewModel>> BuildAdjustmentAuthorizationFormAsync(
            int billingId,
            BillingAdjustViewModel? proposed,
            string preparedBy,
            string? mode,
            CancellationToken cancellationToken)
        {
            try
            {
                var requested = await GetBillingByIdAsync(billingId, cancellationToken);
                if (requested == null)
                {
                    return ServiceResult<BillingAdjustmentAuthorizationFormViewModel>.Failure("Billing not found.", ServiceResultStatus.NotFound);
                }

                var primaryBill = requested.BasicBillingId.HasValue
                    ? await GetBillingByIdAsync(requested.BasicBillingId.Value, cancellationToken) ?? requested
                    : requested;
                var bafBill = requested.BasicBillingId.HasValue
                    ? requested
                    : primaryBill.BafBilling != null
                        ? await GetBillingByIdAsync(primaryBill.BafBilling.MsapBillingId, cancellationToken)
                        : null;

                primaryBill = await PopulateTicketListsAsync(primaryBill, cancellationToken);
                var currentTickets = (primaryBill.PaidDispatchTickets ?? [])
                    .DistinctBy(t => t.DispatchTicketId)
                    .OrderBy(t => t.DateLeft)
                    .ThenBy(t => t.DispatchTicketId)
                    .ToList();

                var schedule = primaryBill.CustomerOrderSlipId.HasValue
                    ? await unitOfWork.VesselSchedule.GetAsync(s => s.CustomerOrderSlipId == primaryBill.CustomerOrderSlipId.Value, cancellationToken)
                    : null;

                var effectiveMode = string.IsNullOrWhiteSpace(mode)
                    ? proposed == null && primaryBill.Status == MsapConstants.BillingStatus.ForCollection ? "reopen" : "adjust"
                    : mode.Trim().ToLowerInvariant();
                var isReopen = string.Equals(effectiveMode, "reopen", StringComparison.OrdinalIgnoreCase);

                var currentBasicGross = currentTickets.Sum(t => t.DispatchBillingAmount);
                var currentBafGross = currentTickets.Sum(t => t.BAFBillingAmount);
                var currentBasicNet = currentTickets.Count > 0 ? currentTickets.Sum(t => t.DispatchNetRevenue) : primaryBill.DispatchAmount;
                var currentBafNet = currentTickets.Count > 0 ? currentTickets.Sum(t => t.BAFNetRevenue) : primaryBill.BAFAmount + (bafBill?.BAFAmount ?? 0m);
                var currentDiscount = currentTickets.Count > 0
                    ? currentTickets.Sum(t => (t.DispatchBillingAmount - t.DispatchNetRevenue) + (t.BAFBillingAmount - t.BAFNetRevenue))
                    : primaryBill.Discount + (bafBill?.Discount ?? 0m);
                var currentNetTotal = currentTickets.Count > 0
                    ? currentTickets.Sum(t => t.TotalNetRevenue)
                    : primaryBill.Amount + (bafBill?.Amount ?? 0m);

                var proposedBasicGross = currentBasicGross;
                var proposedBafGross = currentBafGross;
                var proposedDiscount = currentDiscount;
                var proposedNetTotal = currentNetTotal;

                var changes = new List<BillingAdjustmentChangeRow>();
                var subconWarnings = new List<string>();
                var ticketRows = new List<BillingAdjustmentTicketRow>();

                static bool IsSubconTicket(DispatchTicket t)
                {
                    return t.Tugboat is { IsCompanyOwned: false, TugboatOwnerId: not null };
                }

                static string FormatScope(bool onTariff, bool onBaf)
                {
                    return (onTariff, onBaf) switch
                    {
                        (true, true) => "Total (Basic & BAF)",
                        (true, false) => "Basic (Tariff) only",
                        (false, true) => "BAF only",
                        _ => "None"
                    };
                }

                static string? FormatSignedDelta(decimal before, decimal after, bool isPercent = false)
                {
                    var delta = after - before;
                    if (delta == 0m)
                    {
                        return null;
                    }

                    var sign = delta > 0m ? "+" : string.Empty;
                    return isPercent ? $"{sign}{delta:N2}%" : $"{sign}₱{delta:N2}";
                }

                if (proposed != null)
                {
                    var normalizedDiscountType = string.Equals(proposed.DiscountType, "Flat", StringComparison.OrdinalIgnoreCase)
                        ? "Flat"
                        : "Percentage";
                    var isFlatDiscount = string.Equals(normalizedDiscountType, "Flat", StringComparison.OrdinalIgnoreCase);
                    var clampedDiscountPct = Math.Clamp(proposed.CosDiscountPercent, 0m, 100m);
                    var effectiveDiscount = proposed.SkipCosDiscount || isFlatDiscount ? 0m : clampedDiscountPct;
                    var effectiveFlatTariff = !proposed.SkipCosDiscount && isFlatDiscount && proposed.DiscountOnTariff
                        ? Math.Round(Math.Max(0m, proposed.FlatDiscountTariff), 2)
                        : 0m;
                    var effectiveFlatBaf = !proposed.SkipCosDiscount && isFlatDiscount && proposed.DiscountOnBaf
                        ? Math.Round(Math.Max(0m, proposed.FlatDiscountBaf), 2)
                        : 0m;

                    var currentDiscountType = string.Equals(primaryBill.DiscountType, "Flat", StringComparison.OrdinalIgnoreCase)
                        ? "Flat"
                        : "Percentage";
                    if (!string.Equals(currentDiscountType, normalizedDiscountType, StringComparison.OrdinalIgnoreCase))
                    {
                        changes.Add(new BillingAdjustmentChangeRow
                        {
                            Label = "Discount Mode",
                            Before = currentDiscountType,
                            After = normalizedDiscountType
                        });
                    }

                    if (!isFlatDiscount)
                    {
                        var prevEligibleGross = currentTickets
                            .Where(t => primaryBill.IncludeSubconInDiscount || !IsSubconTicket(t))
                            .Sum(t => (primaryBill.DiscountOnTariff ? t.DispatchBillingAmount : 0m)
                                + (primaryBill.DiscountOnBaf ? t.BAFBillingAmount : 0m));
                        var prevDiscount = schedule != null
                            ? (schedule.SkipCosDiscount ? 0m : (schedule.CosDiscountPercent ?? 0m))
                            : (currentDiscount > 0m && prevEligibleGross > 0m
                                ? Math.Round((currentDiscount / prevEligibleGross) * 100m, 2)
                                : 0m);
                        if (prevDiscount != effectiveDiscount)
                        {
                            changes.Add(new BillingAdjustmentChangeRow
                            {
                                Label = "Customer Discount %",
                                Before = $"{prevDiscount:N2}%",
                                After = $"{effectiveDiscount:N2}%",
                                Delta = FormatSignedDelta(prevDiscount, effectiveDiscount, isPercent: true)
                            });
                        }
                    }
                    else if (primaryBill.FlatDiscountTariff != effectiveFlatTariff || primaryBill.FlatDiscountBaf != effectiveFlatBaf)
                    {
                        changes.Add(new BillingAdjustmentChangeRow
                        {
                            Label = "Flat Discount (Basic / BAF)",
                            Before = $"₱{primaryBill.FlatDiscountTariff:N2} / ₱{primaryBill.FlatDiscountBaf:N2}",
                            After = $"₱{effectiveFlatTariff:N2} / ₱{effectiveFlatBaf:N2}",
                            Delta = FormatSignedDelta(primaryBill.FlatDiscountTariff + primaryBill.FlatDiscountBaf, effectiveFlatTariff + effectiveFlatBaf)
                        });
                    }

                    if (primaryBill.IncludeSubconInDiscount != proposed.IncludeSubconInDiscount)
                    {
                        changes.Add(new BillingAdjustmentChangeRow
                        {
                            Label = "Subcon Discount Eligibility",
                            Before = primaryBill.IncludeSubconInDiscount ? "Included" : "Excluded",
                            After = proposed.IncludeSubconInDiscount ? "Included" : "Excluded"
                        });
                    }

                    if (primaryBill.DiscountOnTariff != proposed.DiscountOnTariff || primaryBill.DiscountOnBaf != proposed.DiscountOnBaf)
                    {
                        changes.Add(new BillingAdjustmentChangeRow
                        {
                            Label = "Discount Scope",
                            Before = FormatScope(primaryBill.DiscountOnTariff, primaryBill.DiscountOnBaf),
                            After = FormatScope(proposed.DiscountOnTariff, proposed.DiscountOnBaf)
                        });
                    }

                    var simulatedTickets = currentTickets.Select(t => new DispatchTicket
                    {
                        DispatchTicketId = t.DispatchTicketId,
                        DispatchNumber = t.DispatchNumber,
                        TotalHours = t.TotalHours,
                        RawDurationHours = t.RawDurationHours,
                        WaiveBafMinimumHours = t.WaiveBafMinimumHours,
                        Tons = t.Tons,
                        Service = t.Service,
                        Tugboat = t.Tugboat,
                        OtherTugChargeLine = t.OtherTugChargeLine,
                        DispatchChargeType = t.DispatchChargeType,
                        BAFChargeType = t.BAFChargeType,
                        DispatchRate = t.DispatchRate,
                        BAFRate = t.BAFRate,
                        DispatchDiscount = t.DispatchDiscount,
                        BAFDiscount = t.BAFDiscount,
                        DispatchBillingAmount = t.DispatchBillingAmount,
                        BAFBillingAmount = t.BAFBillingAmount,
                        DispatchNetRevenue = t.DispatchNetRevenue,
                        BAFNetRevenue = t.BAFNetRevenue,
                        TotalBilling = t.TotalBilling,
                        TotalNetRevenue = t.TotalNetRevenue
                    }).ToList();

                    var ticketInputs = (proposed.Tickets ?? []).ToDictionary(t => t.DispatchTicketId);
                    var basisDiffs = new List<MsapFieldChange>();

                    foreach (var sim in simulatedTickets)
                    {
                        if (ticketInputs.TryGetValue(sim.DispatchTicketId, out var ticketInput))
                        {
                            ApplyTicketBasisChange(sim, ticketInput.DispatchChargeType, ticketInput.BAFChargeType, "Dispatch Basis", basisDiffs);

                            var proposedDispatchRate = Math.Max(0m, ticketInput.DispatchRate);
                            var proposedBafRate = Math.Max(0m, ticketInput.BAFRate);

                            if (sim.DispatchRate != proposedDispatchRate)
                            {
                                changes.Add(new BillingAdjustmentChangeRow
                                {
                                    Label = $"{sim.DispatchNumber} Tariff Rate",
                                    Before = $"₱{sim.DispatchRate:N2}",
                                    After = $"₱{proposedDispatchRate:N2}",
                                    Delta = FormatSignedDelta(sim.DispatchRate, proposedDispatchRate)
                                });
                            }

                            if (sim.BAFRate != proposedBafRate)
                            {
                                changes.Add(new BillingAdjustmentChangeRow
                                {
                                    Label = $"{sim.DispatchNumber} BAF Rate",
                                    Before = $"₱{sim.BAFRate:N2}",
                                    After = $"₱{proposedBafRate:N2}",
                                    Delta = FormatSignedDelta(sim.BAFRate, proposedBafRate)
                                });
                            }

                            sim.DispatchRate = proposedDispatchRate;
                            sim.BAFRate = proposedBafRate;
                        }

                        if (!isFlatDiscount)
                        {
                            var applyForTicket = proposed.IncludeSubconInDiscount || !IsSubconTicket(sim);
                            ScheduledTicketCharges.ApplyDiscount(
                                sim,
                                applyForTicket ? effectiveDiscount : 0m,
                                applyForTicket && proposed.DiscountOnTariff,
                                applyForTicket && proposed.DiscountOnBaf);
                        }
                    }

                    foreach (var diff in basisDiffs)
                    {
                        changes.Add(new BillingAdjustmentChangeRow
                        {
                            Label = diff.Label,
                            Before = diff.Before ?? "—",
                            After = diff.After ?? "—"
                        });
                    }

                    if (isFlatDiscount)
                    {
                        bool IsEligible(DispatchTicket t)
                        {
                            return proposed.IncludeSubconInDiscount || !IsSubconTicket(t);
                        }

                        ScheduledTicketCharges.ApplyFlatDiscount(
                            simulatedTickets,
                            IsEligible,
                            effectiveFlatTariff,
                            effectiveFlatBaf,
                            proposed.DiscountOnTariff,
                            proposed.DiscountOnBaf);
                    }

                    proposedBasicGross = simulatedTickets.Sum(t => t.DispatchBillingAmount);
                    proposedBafGross = simulatedTickets.Sum(t => t.BAFBillingAmount);
                    var proposedBasicNet = simulatedTickets.Sum(t => t.DispatchNetRevenue);
                    var proposedBafNet = simulatedTickets.Sum(t => t.BAFNetRevenue);
                    proposedDiscount = simulatedTickets.Sum(t => (t.DispatchBillingAmount - t.DispatchNetRevenue) + (t.BAFBillingAmount - t.BAFNetRevenue));
                    proposedNetTotal = simulatedTickets.Sum(t => t.TotalNetRevenue);

                    if (currentDiscount != proposedDiscount)
                    {
                        changes.Add(new BillingAdjustmentChangeRow
                        {
                            Label = "Total Discount Applied",
                            Before = $"₱{currentDiscount:N2}",
                            After = $"₱{proposedDiscount:N2}",
                            Delta = FormatSignedDelta(currentDiscount, proposedDiscount)
                        });
                    }

                    if (currentBasicNet != proposedBasicNet)
                    {
                        changes.Add(new BillingAdjustmentChangeRow
                        {
                            Label = "Basic Charges After Discount",
                            Before = $"₱{currentBasicNet:N2}",
                            After = $"₱{proposedBasicNet:N2}",
                            Delta = FormatSignedDelta(currentBasicNet, proposedBasicNet)
                        });
                    }

                    if (currentBafNet != proposedBafNet)
                    {
                        changes.Add(new BillingAdjustmentChangeRow
                        {
                            Label = "BAF Charges After Discount",
                            Before = $"₱{currentBafNet:N2}",
                            After = $"₱{proposedBafNet:N2}",
                            Delta = FormatSignedDelta(currentBafNet, proposedBafNet)
                        });
                    }

                    if (currentNetTotal != proposedNetTotal)
                    {
                        changes.Add(new BillingAdjustmentChangeRow
                        {
                            Label = "Total Billing Amount",
                            Before = $"₱{currentNetTotal:N2}",
                            After = $"₱{proposedNetTotal:N2}",
                            Delta = FormatSignedDelta(currentNetTotal, proposedNetTotal),
                            IsTotal = true
                        });
                    }

                    for (var i = 0; i < currentTickets.Count; i++)
                    {
                        var curr = currentTickets[i];
                        var sim = simulatedTickets[i];
                        var isSubcon = IsSubconTicket(curr);
                        var subconCost = curr.OtherTugChargeLine?.Amount;
                        var isBelowCost = isSubcon && subconCost.HasValue && sim.TotalNetRevenue < subconCost.Value;
                        if (isBelowCost)
                        {
                            subconWarnings.Add($"{curr.DispatchNumber} (Proposed net ₱{sim.TotalNetRevenue:N2} is below Subcon AP cost ₱{subconCost!.Value:N2})");
                        }

                        var rowChanged = !string.Equals(curr.DispatchChargeType ?? "Per hour", sim.DispatchChargeType ?? "Per hour", StringComparison.Ordinal)
                            || !string.Equals(curr.BAFChargeType ?? "Per hour", sim.BAFChargeType ?? "Per hour", StringComparison.Ordinal)
                            || curr.DispatchRate != sim.DispatchRate
                            || curr.BAFRate != sim.BAFRate
                            || curr.TotalNetRevenue != sim.TotalNetRevenue;

                        ticketRows.Add(new BillingAdjustmentTicketRow
                        {
                            DispatchNumber = curr.DispatchNumber,
                            TugboatName = curr.Tugboat?.TugboatName ?? "—",
                            ServiceName = MsapConstants.FormatServiceDisplay(curr.Service?.ServiceNumber, curr.Service?.ServiceName ?? "—", curr.Tons),
                            TotalHours = curr.TotalHours,
                            CurrentBasicBasis = curr.DispatchChargeType ?? "Per hour",
                            ProposedBasicBasis = sim.DispatchChargeType ?? "Per hour",
                            CurrentBasicRate = curr.DispatchRate,
                            ProposedBasicRate = sim.DispatchRate,
                            CurrentBafBasis = curr.BAFChargeType ?? "Per hour",
                            ProposedBafBasis = sim.BAFChargeType ?? "Per hour",
                            CurrentBafRate = curr.BAFRate,
                            ProposedBafRate = sim.BAFRate,
                            CurrentNet = curr.TotalNetRevenue,
                            ProposedNet = sim.TotalNetRevenue,
                            IsChanged = rowChanged,
                            IsSubcon = isSubcon,
                            IsBelowSubconCost = isBelowCost
                        });
                    }
                }
                else
                {
                    foreach (var curr in currentTickets)
                    {
                        ticketRows.Add(new BillingAdjustmentTicketRow
                        {
                            DispatchNumber = curr.DispatchNumber,
                            TugboatName = curr.Tugboat?.TugboatName ?? "—",
                            ServiceName = MsapConstants.FormatServiceDisplay(curr.Service?.ServiceNumber, curr.Service?.ServiceName ?? "—", curr.Tons),
                            TotalHours = curr.TotalHours,
                            CurrentBasicBasis = curr.DispatchChargeType ?? "Per hour",
                            ProposedBasicBasis = curr.DispatchChargeType ?? "Per hour",
                            CurrentBasicRate = curr.DispatchRate,
                            ProposedBasicRate = curr.DispatchRate,
                            CurrentBafBasis = curr.BAFChargeType ?? "Per hour",
                            ProposedBafBasis = curr.BAFChargeType ?? "Per hour",
                            CurrentBafRate = curr.BAFRate,
                            ProposedBafRate = curr.BAFRate,
                            CurrentNet = curr.TotalNetRevenue,
                            ProposedNet = curr.TotalNetRevenue,
                            IsChanged = false,
                            IsSubcon = IsSubconTicket(curr),
                            IsBelowSubconCost = false
                        });
                    }
                }

                var savedReason = string.IsNullOrWhiteSpace(proposed?.Reason) ? null : proposed.Reason.Trim();
                if (!isReopen && proposed == null)
                {
                    var adjustmentLogs = await unitOfWork.MsapAdjustmentLog.GetAllAsync(
                        a => a.DocumentType == "Billing" && a.RecordId == primaryBill.MsapBillingId,
                        cancellationToken);
                    var latestLog = adjustmentLogs
                        .OrderByDescending(a => a.EditedDate)
                        .ThenByDescending(a => a.Id)
                        .FirstOrDefault();

                    if (latestLog != null)
                    {
                        if (string.IsNullOrWhiteSpace(savedReason) && !string.IsNullOrWhiteSpace(latestLog.Reason))
                        {
                            savedReason = latestLog.Reason.Trim();
                        }

                        if (!string.IsNullOrWhiteSpace(latestLog.ChangesJson))
                        {
                            try
                            {
                                var savedDiffs = System.Text.Json.JsonSerializer.Deserialize<List<MsapFieldChange>>(latestLog.ChangesJson) ?? [];
                                var excludedFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                                {
                                    "PeriodStatus",
                                    "Status",
                                    "Revision"
                                };

                                foreach (var diff in savedDiffs)
                                {
                                    if (string.IsNullOrWhiteSpace(diff.Field)
                                        || excludedFields.Contains(diff.Field)
                                        || diff.Field.EndsWith("_NetAmount", StringComparison.OrdinalIgnoreCase)
                                        || diff.Field.StartsWith("AgencyIncentive", StringComparison.OrdinalIgnoreCase)
                                        || diff.Field.StartsWith("AgentCommission", StringComparison.OrdinalIgnoreCase))
                                    {
                                        continue;
                                    }

                                    string? deltaText = null;
                                    var beforeClean = diff.Before?.Replace("₱", string.Empty, StringComparison.Ordinal).Trim();
                                    var afterClean = diff.After?.Replace("₱", string.Empty, StringComparison.Ordinal).Trim();
                                    var isPercent = (beforeClean?.EndsWith('%') ?? false) || (afterClean?.EndsWith('%') ?? false);
                                    var beforeParse = isPercent ? beforeClean?.TrimEnd('%').Trim() : beforeClean;
                                    var afterParse = isPercent ? afterClean?.TrimEnd('%').Trim() : afterClean;
                                    if (decimal.TryParse(beforeParse, System.Globalization.NumberStyles.Number | System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var beforeVal)
                                        && decimal.TryParse(afterParse, System.Globalization.NumberStyles.Number | System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var afterVal)
                                        && beforeVal != afterVal)
                                    {
                                        deltaText = isPercent
                                            ? $"{(afterVal - beforeVal > 0m ? "+" : "")}{(afterVal - beforeVal):N2}%"
                                            : FormatSignedDelta(beforeVal, afterVal);
                                    }

                                    var isMoneyField = !isPercent && (diff.Field is "DiscountAmount" or "DispatchAmount" or "BAFAmount" or "Amount"
                                        || diff.Field.EndsWith("_DispatchRate", StringComparison.OrdinalIgnoreCase)
                                        || diff.Field.EndsWith("_BAFRate", StringComparison.OrdinalIgnoreCase));
                                    var beforeDisplay = string.IsNullOrWhiteSpace(diff.Before)
                                        ? "—"
                                        : isMoneyField && !diff.Before.TrimStart().StartsWith('₱')
                                            ? $"₱{diff.Before.Trim()}"
                                            : diff.Before.Trim();
                                    var afterDisplay = string.IsNullOrWhiteSpace(diff.After)
                                        ? "—"
                                        : isMoneyField && !diff.After.TrimStart().StartsWith('₱')
                                            ? $"₱{diff.After.Trim()}"
                                            : diff.After.Trim();

                                    changes.Add(new BillingAdjustmentChangeRow
                                    {
                                        Label = diff.Label,
                                        Before = beforeDisplay,
                                        After = afterDisplay,
                                        Delta = deltaText,
                                        IsTotal = string.Equals(diff.Field, "Amount", StringComparison.OrdinalIgnoreCase)
                                    });
                                }
                            }
                            catch (System.Text.Json.JsonException)
                            {
                                // Ignore malformed change JSON.
                            }
                        }
                    }
                }

                var isFinalized = primaryBill.PeriodStatus is MsapPeriodStatus.Final or MsapPeriodStatus.Adjusted
                    || (bafBill?.PeriodStatus is MsapPeriodStatus.Final or MsapPeriodStatus.Adjusted);
                var periodLabel = primaryBill.PeriodStatus switch
                {
                    MsapPeriodStatus.Final => "Finalized Period",
                    MsapPeriodStatus.Adjusted => "Adjusted Period",
                    _ => isFinalized ? "Finalized Period" : "Open Period"
                };

                string? triggerLabel = null;
                string? triggerRemarks = null;
                if (isReopen)
                {
                    triggerLabel = "Reopen Approved Billing";
                    triggerRemarks = isFinalized
                        ? "Finalized-period billing requires signed authorization prior to reopening."
                        : "Reopening returns billing to For Posting and voids its recorded Sales Book entry.";
                }
                else if (primaryBill.RejectedAt.HasValue)
                {
                    var rejectedBy = !string.IsNullOrWhiteSpace(primaryBill.RejectedByUser?.Name)
                        ? primaryBill.RejectedByUser.Name.Trim()
                        : primaryBill.RejectedByUser?.UserName ?? primaryBill.RejectedByUserId ?? "Reviewer";
                    triggerLabel = $"Revision Requested by {rejectedBy} ({primaryBill.RejectedAt.Value:dd MMM yyyy HH:mm})";
                    triggerRemarks = primaryBill.RejectionReason;
                }
                else if (primaryBill.UnpostedDate.HasValue)
                {
                    var unpostedBy = string.IsNullOrWhiteSpace(primaryBill.UnpostedBy) ? "Finance" : primaryBill.UnpostedBy;
                    triggerLabel = $"Reopened by {unpostedBy} ({primaryBill.UnpostedDate.Value:dd MMM yyyy HH:mm})";
                    triggerRemarks = primaryBill.UnpostRemarks;
                }

                var cos = primaryBill.CustomerOrderSlip;
                if (cos == null)
                {
                    var ticketCosId = currentTickets.Select(t => t.CustomerOrderSlipId).FirstOrDefault(cid => cid.HasValue);
                    if (ticketCosId.HasValue)
                    {
                        cos = await unitOfWork.CustomerOrderSlip.GetAsync(c => c.CustomerOrderSlipId == ticketCosId.Value, cancellationToken);
                    }
                }

                var cosNumber = !string.IsNullOrWhiteSpace(cos?.CustomerOrderSlipNumber)
                    ? cos.CustomerOrderSlipNumber
                    : !string.IsNullOrWhiteSpace(cos?.COSNumber)
                        ? cos.COSNumber
                        : null;

                var targetRevision = isReopen ? primaryBill.Revision + 1 : primaryBill.Revision;
                var formRef = $"{(isReopen ? "REOPEN" : "ADJ")}-{primaryBill.MsapBillingNumber}-R{targetRevision}";

                var formVm = new BillingAdjustmentAuthorizationFormViewModel
                {
                    MsapBillingId = requested.MsapBillingId,
                    MsapBillingNumber = primaryBill.MsapBillingNumber,
                    BafBillingNumber = bafBill?.MsapBillingNumber,
                    FormReference = formRef,
                    GeneratedAt = DateTimeHelper.GetCurrentPhilippineTime(),
                    PreparedBy = string.IsNullOrWhiteSpace(preparedBy) ? "System" : preparedBy,
                    Mode = effectiveMode,
                    IsFinalizedPeriod = isFinalized,
                    PeriodStatusLabel = periodLabel,
                    BillingDate = primaryBill.Date,
                    CustomerName = primaryBill.Customer?.CustomerName ?? "—",
                    BillToName = primaryBill.Principal?.PrincipalName ?? primaryBill.Customer?.CustomerName ?? "—",
                    VesselName = primaryBill.Vessel?.VesselName ?? "—",
                    VoyageNumber = primaryBill.VoyageNumber,
                    PortName = primaryBill.Port?.PortName ?? "—",
                    TerminalName = primaryBill.Terminal?.TerminalName ?? "—",
                    COSNumber = cosNumber,
                    CurrentRevision = primaryBill.Revision,
                    ProposedRevision = targetRevision,
                    TriggerLabel = triggerLabel,
                    TriggerRemarks = triggerRemarks,
                    Reason = savedReason,
                    HasProposedChanges = changes.Count > 0,
                    Changes = changes,
                    Tickets = ticketRows,
                    SubconMarginWarnings = subconWarnings,
                    CurrentBasicGross = currentBasicGross,
                    ProposedBasicGross = proposedBasicGross,
                    CurrentBafGross = currentBafGross,
                    ProposedBafGross = proposedBafGross,
                    CurrentDiscount = currentDiscount,
                    ProposedDiscount = proposedDiscount,
                    CurrentNetTotal = currentNetTotal,
                    ProposedNetTotal = proposedNetTotal
                };

                return ServiceResult<BillingAdjustmentAuthorizationFormViewModel>.Success(formVm);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to build adjustment authorization form for billing {Id}", billingId);
                return ServiceResult<BillingAdjustmentAuthorizationFormViewModel>.Failure(ExceptionHelper.GetErrorMessage(ex));
            }
        }

        public async Task<ServiceResult> PostBillingAsync(int id, string username, CancellationToken cancellationToken, string approverUserId, int reviewedRevision)
        {
            try
            {
                var billing = await unitOfWork.Billing.GetAsync(b => b.MsapBillingId == id, cancellationToken);
                if (billing == null)
                {
                    return ServiceResult.Failure("Billing not found.", ServiceResultStatus.NotFound);
                }

                var isReopenedRevision = billing.UnpostedDate.HasValue
                    || billing.PeriodStatus is MsapPeriodStatus.Final or MsapPeriodStatus.Adjusted;
                if (!isReopenedRevision)
                {
                    var guard = await GuardClosedPeriodAsync(billing.Date, cancellationToken);
                    if (guard != null)
                    {
                        return guard;
                    }
                }

                if (billing.IsPendingAuthorizationUpload)
                {
                    return ServiceResult.Failure($"Billing #{billing.MsapBillingNumber} requires a signed adjustment authorization document before final approval.", ServiceResultStatus.ValidationError);
                }

                string? progressBlocker = await JobProgressCalculator.GetBillingBlockerAsync(unitOfWork, billing, JobProgressCalculator.PostingStage, cancellationToken);
                if (progressBlocker != null)
                {
                    return ServiceResult.Failure(progressBlocker);
                }

                await unitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    var related = billing.BasicBilling ?? billing.BafBilling;
                    foreach (int billingId in new[] { billing.MsapBillingId, related?.MsapBillingId ?? billing.MsapBillingId }.Distinct().OrderBy(value => value))
                    {
                        _ = await unitOfWork.Billing.GetForUpdateAsync(billingId, cancellationToken)
                            ?? throw new InvalidOperationException("This billing preparation no longer exists.");
                    }
                    var model = billing;
                    if (string.IsNullOrEmpty(approverUserId) || !await accessControl.HasAccessAsync(approverUserId, ProcedureEnum.ApproveFinalBilling))
                    {
                        throw new InvalidOperationException("You do not have permission to approve final bills.");
                    }
                    if (model.Revision != reviewedRevision)
                    {
                        throw new InvalidOperationException("This bill changed. Review the current revision before approving.");
                    }
                    var lockedGuard = isReopenedRevision ? null : await GuardClosedPeriodAsync(model.Date, cancellationToken);
                    string? lockedBlocker = await JobProgressCalculator.GetBillingBlockerAsync(unitOfWork, model, JobProgressCalculator.PostingStage, cancellationToken);
                    if (lockedGuard != null || lockedBlocker != null)
                    {
                        throw new InvalidOperationException(lockedGuard?.Message ?? lockedBlocker);
                    }

                    if (model.Status != MsapConstants.BillingStatus.Reviewed)
                    {
                        throw new InvalidOperationException(model.Status == MsapConstants.BillingStatus.ForPosting
                            ? $"Billing #{model.MsapBillingNumber} must be endorsed by a Reviewer before final approval."
                            : $"Billing #{model.MsapBillingNumber} is already {model.Status}.");
                    }
                    if (model.ReviewedRevision != model.Revision || string.IsNullOrEmpty(model.ReviewedByUserId) || !model.ReviewedAt.HasValue)
                    {
                        throw new InvalidOperationException("This billing must be reviewed at the current revision before final approval.");
                    }
                    if (model.IsPendingAuthorizationUpload)
                    {
                        throw new InvalidOperationException($"Billing #{model.MsapBillingNumber} requires a signed adjustment authorization document before final approval.");
                    }

                    // Actual tickets become billed after both numbered components are approved.
                    if (related == null || related.Status is MsapConstants.BillingStatus.ForCollection or MsapConstants.BillingStatus.Collected)
                    {
                        int sourceId = model.BasicBillingId ?? model.MsapBillingId;
                        var linkedTickets = await unitOfWork.DispatchTicket.GetAllAsync(dt => dt.BillingId == sourceId, cancellationToken);
                        foreach (var dt in linkedTickets)
                        {
                            dt.Status = MsapConstants.DispatchTicketStatus.Billed;
                        }
                    }

                    var customer = await unitOfWork.Customer.GetAsync(c => c.CustomerId == model.CustomerId, cancellationToken);
                    if (customer == null)
                    {
                        throw new InvalidOperationException("Customer not found.");
                    }

                    model.Customer = customer;

                    if (model.PrincipalId.HasValue && model.PrincipalId != 0)
                    {
                        model.Principal = await unitOfWork.Principal.GetAsync(p => p.PrincipalId == model.PrincipalId.Value, cancellationToken);
                    }
                    model.Vessel = await unitOfWork.Vessel.GetAsync(v => v.VesselId == model.VesselId, cancellationToken) ?? null!;

                    DateTime approvedAt = DateTimeHelper.GetCurrentPhilippineTime();
                    var salesBook = BillingBookEntries.Create(model, approvedAt, username, approverUserId);
                    await unitOfWork.Billing.AddSalesBookAsync(salesBook, cancellationToken);
                    await unitOfWork.Billing.RecognizeCommissionLiabilityAsync(model, username, cancellationToken);

                    model.ApprovedRevision = model.Revision;
                    model.ApprovedByUserId = approverUserId;
                    model.ApprovedAt = approvedAt;
                    model.Status = MsapConstants.BillingStatus.ForCollection;

                    await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username, $"Approved final billing #{model.MsapBillingNumber}, revision {model.Revision}", "Billing", model.MsapBillingId, model.MsapBillingNumber)
                    { UserId = approverUserId, ActorName = salesBook.ApprovedByName }, cancellationToken);
                    await unitOfWork.SaveAsync(cancellationToken);

                    if (model.CustomerOrderSlipId.HasValue)
                    {
                        await customerOrderSlipService.TryAutoCloseAsync(model.CustomerOrderSlipId.Value, username, cancellationToken);
                    }
                }, cancellationToken);

                return ServiceResult.Success("Final bill approved successfully.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to approve final billing {BillingId}", id);
                return ServiceResult.Failure($"Failed to approve final billing: {ExceptionHelper.GetErrorMessage(ex)}");
            }
        }

        public async Task<ServiceResult> ReopenBillingForRevisionAsync(int id, string reason, string username, string approverUserId, CancellationToken cancellationToken, IFormFile? authorizationFile = null)
        {
            string? uploadedAttachment = null;
            try
            {
                if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 5)
                {
                    return ServiceResult.Failure("Please provide a valid reason for reopening this billing (minimum 5 characters).", ServiceResultStatus.ValidationError);
                }

                var billing = await unitOfWork.Billing.GetAsync(b => b.MsapBillingId == id, cancellationToken);
                if (billing == null)
                {
                    return ServiceResult.Failure("Billing not found.", ServiceResultStatus.NotFound);
                }

                if (string.IsNullOrEmpty(approverUserId) || !await accessControl.HasAccessAsync(approverUserId, ProcedureEnum.ReverseBilling))
                {
                    return ServiceResult.Failure("You do not have permission to reopen approved billings.", ServiceResultStatus.ValidationError);
                }

                if (billing.Status != MsapConstants.BillingStatus.ForCollection || billing.AmountPaid > 0 || billing.IsPaid || billing.CollectionId.HasValue)
                {
                    return ServiceResult.Failure("Cannot reopen billing: it has recorded collections or has already been collected. Void or cancel the collections first.", ServiceResultStatus.ValidationError);
                }

                var related = billing.BasicBilling ?? billing.BafBilling;
                var targetBillsPreview = new[] { billing, related }.Where(b => b != null).Distinct().ToList();
                foreach (var previewBill in targetBillsPreview)
                {
                    var activeCv = await unitOfWork.Billing.GetActiveCommissionVoucherNumberAsync(previewBill!.MsapBillingId, cancellationToken);
                    if (!string.IsNullOrEmpty(activeCv))
                    {
                        return ServiceResult.Failure($"Cannot reopen billing #{previewBill.MsapBillingNumber}: active Check Voucher {activeCv} exists in IBS AP. Void or cancel the check voucher first.", ServiceResultStatus.ValidationError);
                    }
                }
                var requiresAuthorizationDoc = targetBillsPreview.Any(b => b!.PeriodStatus is MsapPeriodStatus.Final or MsapPeriodStatus.Adjusted);

                if (requiresAuthorizationDoc && authorizationFile is not { Length: > 0 })
                {
                    return ServiceResult.Failure("An approved authorization document (PDF, PNG, or JPEG) is required to reopen a finalized-period billing.", ServiceResultStatus.ValidationError);
                }

                if (authorizationFile is { Length: > 0 })
                {
                    if (!await OtherTugChargeService.IsSupportedDocumentAsync(authorizationFile, cancellationToken))
                    {
                        return ServiceResult.Failure("Upload a valid PDF, PNG, or JPEG authorization document of up to 10 MB.", ServiceResultStatus.ValidationError);
                    }
                    if (cloudStorageService == null)
                    {
                        return ServiceResult.Failure("Storage service is not configured for authorization documents.");
                    }
                    string extension = Path.GetExtension(authorizationFile.FileName).ToLowerInvariant();
                    uploadedAttachment = $"adjustment-auth-{Guid.NewGuid():N}{extension}";
                    await cloudStorageService.UploadFileAsync(authorizationFile, uploadedAttachment);
                }

                await unitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    var relatedInTx = billing.BasicBilling ?? billing.BafBilling;
                    var targetBills = new[] { billing, relatedInTx }
                        .Where(b => b != null)
                        .Cast<Billing>()
                        .DistinctBy(b => b.MsapBillingId)
                        .OrderBy(b => b.MsapBillingId)
                        .ToList();

                    for (var i = 0; i < targetBills.Count; i++)
                    {
                        targetBills[i] = await unitOfWork.Billing.GetForUpdateAsync(targetBills[i].MsapBillingId, cancellationToken)
                            ?? throw new InvalidOperationException("This billing no longer exists.");
                    }

                    foreach (var bill in targetBills)
                    {
                        if (bill.Status != MsapConstants.BillingStatus.ForCollection)
                        {
                            throw new InvalidOperationException($"Cannot reopen billing #{bill.MsapBillingNumber}: status is {bill.Status}.");
                        }
                        if (bill.AmountPaid > 0 || bill.IsPaid || bill.CollectionId.HasValue)
                        {
                            throw new InvalidOperationException($"Cannot reopen billing #{bill.MsapBillingNumber}: collections exist.");
                        }

                        var activeCv = await unitOfWork.Billing.GetActiveCommissionVoucherNumberAsync(bill.MsapBillingId, cancellationToken);
                        if (!string.IsNullOrEmpty(activeCv))
                        {
                            throw new InvalidOperationException($"Cannot reopen billing #{bill.MsapBillingNumber}: active Check Voucher {activeCv} exists in IBS AP. Void or cancel the check voucher first.");
                        }
                    }

                    if (targetBills.Any(b => b.PeriodStatus is MsapPeriodStatus.Final or MsapPeriodStatus.Adjusted)
                        && string.IsNullOrEmpty(uploadedAttachment))
                    {
                        throw new InvalidOperationException("An approved authorization document (PDF, PNG, or JPEG) is required to reopen a finalized-period billing.");
                    }

                    foreach (var bill in targetBills)
                    {
                        var priorRevision = bill.Revision;
                        var priorStatus = bill.Status;

                        bill.Revision += 1;
                        bill.Status = MsapConstants.BillingStatus.ForPosting;
                        bill.UnpostedBy = username;
                        bill.UnpostedDate = DateTimeHelper.GetCurrentPhilippineTime();
                        bill.UnpostRemarks = reason.Trim();
                        bill.ReviewedRevision = null;
                        bill.ReviewedByUserId = null;
                        bill.ReviewedAt = null;
                        bill.ApprovedRevision = null;
                        bill.ApprovedByUserId = null;
                        bill.ApprovedAt = null;

                        await unitOfWork.Billing.VoidSalesBookAsync(bill.MsapBillingId, priorRevision, username, reason.Trim(), cancellationToken);
                        await unitOfWork.Billing.ReverseCommissionLiabilityAsync(bill, cancellationToken, username);

                        if (bill.PeriodStatus is MsapPeriodStatus.Final or MsapPeriodStatus.Adjusted)
                        {
                            var priorPeriodStatus = bill.PeriodStatus;
                            var reopenChanges = new List<MsapFieldChange>();
                            if (bill.PeriodStatus == MsapPeriodStatus.Final)
                            {
                                bill.PeriodStatus = MsapPeriodStatus.Adjusted;
                                reopenChanges.Add(new MsapFieldChange { Field = "PeriodStatus", Label = "Period Status", Before = priorPeriodStatus, After = MsapPeriodStatus.Adjusted });
                            }
                            reopenChanges.Add(new MsapFieldChange { Field = "Status", Label = "Status", Before = priorStatus, After = MsapConstants.BillingStatus.ForPosting });
                            reopenChanges.Add(new MsapFieldChange { Field = "Revision", Label = "Revision", Before = priorRevision.ToString(), After = bill.Revision.ToString() });
                            var log = new MsapAdjustmentLog
                            {
                                DocumentType = "Billing",
                                RecordId = bill.MsapBillingId,
                                ReferenceNumber = bill.MsapBillingNumber,
                                Reason = reason.Trim(),
                                AttachmentUrl = uploadedAttachment,
                                ChangesJson = System.Text.Json.JsonSerializer.Serialize(reopenChanges),
                                EditedBy = username,
                                EditedDate = DateTimeHelper.GetCurrentPhilippineTime()
                            };
                            await unitOfWork.MsapAdjustmentLog.AddAsync(log, cancellationToken);
                        }

                        await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username, $"Reopened billing #{bill.MsapBillingNumber} for revision (rev {bill.Revision}). Reason: {reason.Trim()}", "Billing", bill.MsapBillingId, bill.MsapBillingNumber), cancellationToken);
                    }

                    int sourceId = billing.BasicBillingId ?? billing.MsapBillingId;
                    var linkedTickets = await unitOfWork.DispatchTicket.GetAllAsync(dt => dt.BillingId == sourceId, cancellationToken);
                    foreach (var dt in linkedTickets)
                    {
                        dt.Status = MsapConstants.DispatchTicketStatus.ForBilling;
                    }

                    if (billing.CustomerOrderSlipId.HasValue)
                    {
                        var cos = await unitOfWork.CustomerOrderSlip.GetAsync(c => c.CustomerOrderSlipId == billing.CustomerOrderSlipId.Value, cancellationToken);
                        if (cos?.Status == MsapConstants.CustomerOrderSlipStatus.Closed)
                        {
                            cos.Status = MsapConstants.CustomerOrderSlipStatus.Open;
                            cos.EditedBy = username;
                            cos.EditedDate = DateTimeHelper.GetCurrentPhilippineTime();
                        }
                        var schedule = await unitOfWork.VesselSchedule.GetAsync(s => s.CustomerOrderSlipId == billing.CustomerOrderSlipId.Value, cancellationToken);
                        if (schedule?.Status == MsapConstants.VesselScheduleStatus.Completed)
                        {
                            schedule = await unitOfWork.VesselSchedule.GetForUpdateAsync(schedule.VesselScheduleId, cancellationToken);
                            if (schedule != null)
                            {
                                schedule.Status = MsapConstants.VesselScheduleStatus.Confirmed;
                                schedule.EditedBy = username;
                                schedule.EditedDate = DateTimeHelper.GetCurrentPhilippineTime();
                            }
                        }
                    }

                    await unitOfWork.SaveAsync(cancellationToken);
                }, cancellationToken);

                return ServiceResult.Success($"Billing #{billing.MsapBillingNumber} reopened for revision successfully.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to reopen billing {BillingId} for revision", id);
                return ServiceResult.Failure($"Failed to reopen billing for revision: {ExceptionHelper.GetErrorMessage(ex)}");
            }
        }

        public async Task<ServiceResult> DeleteBillingAsync(int id, string username, CancellationToken cancellationToken)
        {
            try
            {
                await unitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    var selected = await unitOfWork.Billing.GetAsync(b => b.MsapBillingId == id, cancellationToken)
                        ?? throw new InvalidOperationException("Billing not found.");
                    var basic = selected.BasicBilling ?? selected;
                    var pair = new List<Billing> { basic };
                    if (basic.BafBilling != null)
                    {
                        pair.Add(basic.BafBilling);
                    }
                    foreach (var bill in pair.OrderBy(b => b.MsapBillingId))
                    {
                        _ = await unitOfWork.Billing.GetForUpdateAsync(bill.MsapBillingId, cancellationToken)
                            ?? throw new InvalidOperationException("This billing preparation no longer exists.");
                        if (!IsUnapprovedDraft(bill))
                        {
                            throw new InvalidOperationException("Only unapproved, unpaid drafts can be discarded. Both Basic and BAF bills must qualify.");
                        }
                        if (bill.PeriodStatus is MsapPeriodStatus.Final or MsapPeriodStatus.Adjusted)
                        {
                            throw new InvalidOperationException("Finalized-period bills cannot be discarded.");
                        }
                        var billGuard = await GuardClosedPeriodAsync(bill.Date, cancellationToken);
                        if (billGuard != null)
                        {
                            throw new InvalidOperationException(billGuard.Message);
                        }
                    }
                    if ((await unitOfWork.Billing.GetBillingIdsWithSalesBookAsync(pair.Select(b => b.MsapBillingId).ToList(), cancellationToken)).Count > 0)
                    {
                        throw new InvalidOperationException("This preparation has Sales Book history and cannot be discarded. Approved bills must be retained.");
                    }
                    var tickets = (await unitOfWork.DispatchTicket.GetAllAsync(t => t.BillingId == basic.MsapBillingId, cancellationToken)).ToList();
                    foreach (var ticketDate in tickets.Select(t => t.Date).Distinct())
                    {
                        var ticketGuard = await GuardClosedPeriodAsync(ticketDate, cancellationToken);
                        if (ticketGuard != null)
                        {
                            throw new InvalidOperationException(ticketGuard.Message);
                        }
                    }
                    foreach (var ticket in tickets)
                    {
                        ticket.Billing = null;
                        ticket.BillingId = null;
                        ticket.Status = MsapConstants.DispatchTicketStatus.ForBilling;
                    }
                    if (basic.CustomerOrderSlipId.HasValue && tickets.Count > 0)
                    {
                        var booking = await unitOfWork.VesselSchedule.GetAsync(s => s.CustomerOrderSlipId == basic.CustomerOrderSlipId.Value, cancellationToken);
                        var schedule = booking == null ? null : await unitOfWork.VesselSchedule.GetScheduleWithDetailsAsync(booking.VesselScheduleId, cancellationToken);
                        if (schedule != null)
                        {
                            foreach (var ticket in tickets.Where(t => t.VesselScheduleServiceEntryId.HasValue && t.Status != MsapConstants.DispatchTicketStatus.Deleted))
                            {
                                await ScheduledTicketCharges.ApplyAsync(unitOfWork, ticket, schedule, username, cancellationToken);
                            }
                            SbmaShareCalculator.Apply(tickets.Where(t => t.Status != MsapConstants.DispatchTicketStatus.Deleted), schedule.SbmaEnabled);
                        }
                    }
                    foreach (var bill in pair.AsEnumerable().Reverse())
                    {
                        await unitOfWork.Billing.RemoveAsync(bill, cancellationToken);
                        await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username, $"Discarded draft billing #{bill.MsapBillingNumber}", "Billing", bill.MsapBillingId, bill.MsapBillingNumber), cancellationToken);
                    }
                    if (basic.CustomerOrderSlipId.HasValue)
                    {
                        var job = await unitOfWork.CustomerOrderSlip.GetAsync(j => j.CustomerOrderSlipId == basic.CustomerOrderSlipId.Value, cancellationToken);
                        if (job != null)
                        {
                            if (job.Status == MsapConstants.CustomerOrderSlipStatus.Closed)
                            {
                                job.Status = MsapConstants.CustomerOrderSlipStatus.Open;
                            }
                            await unitOfWork.AuditTrail.AddAsync(new AuditTrail(username,
                                $"Discarded draft billing preparation {string.Join(", ", pair.Select(b => $"#{b.MsapBillingNumber}"))}; actual service tickets retained.",
                                "COS", job.CustomerOrderSlipId, job.CustomerOrderSlipNumber), cancellationToken);
                        }
                    }
                    await unitOfWork.SaveAsync(cancellationToken);
                }, cancellationToken);
                return ServiceResult.Success("Draft billing preparation discarded. Actual service tickets are available for billing again.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to discard draft billing");
                return ServiceResult.Failure(ExceptionHelper.GetErrorMessage(ex));
            }
        }

        public async Task<(IEnumerable<Billing> Data, int RecordsFiltered, int TotalRecords)> GetPagedBillingsAsync(DataTablesParameters parameters, CancellationToken cancellationToken, int? customerOrderSlipId = null)
        {
            var (data, filtered, total) = await unitOfWork.Billing.GetPagedBillingsAsync(parameters, cancellationToken, customerOrderSlipId);
            List<Billing> billings = data.ToList();
            List<int> preparationIds = billings
                .SelectMany(b => new[] { b.MsapBillingId, b.BasicBillingId ?? b.MsapBillingId, b.BafBilling?.MsapBillingId ?? b.MsapBillingId })
                .Distinct().ToList();
            List<int> history = await unitOfWork.Billing.GetBillingIdsWithSalesBookAsync(preparationIds, cancellationToken);
            foreach (Billing bill in billings)
            {
                Billing basic = bill.BasicBilling ?? bill;
                Billing? baf = basic.BafBilling;
                bill.CanDiscard = IsUnapprovedDraft(basic) && !history.Contains(basic.MsapBillingId)
                    && (baf == null || (IsUnapprovedDraft(baf) && !history.Contains(baf.MsapBillingId)));
            }
            return (billings, filtered, total);
        }

        public async Task<List<object>> GetBillableCustomerOrderSlipsAsync(int customerId, CancellationToken cancellationToken, int? currentCustomerOrderSlipId = null)
        {
            var result = await unitOfWork.CustomerOrderSlip.SearchBillableCustomerOrderSlipsAsync("", customerId, 999, cancellationToken, currentCustomerOrderSlipId);

            return result.Select(j => (object)new
            {
                value = j.CustomerOrderSlipId,
                name = j.CustomerOrderSlipNumber,
                description = j.Remarks ?? ""
            }).ToList();
        }

        public async Task<ServiceResult<CustomerOrderSlipBillingDto>> GetDispatchTicketsByCustomerOrderSlipAsync(int customerOrderSlipId, CancellationToken cancellationToken)
        {
            var customerOrderSlip = await unitOfWork.CustomerOrderSlip.GetCustomerOrderSlipWithDetailsAsync(customerOrderSlipId, cancellationToken);
            if (customerOrderSlip == null)
            {
                return ServiceResult<CustomerOrderSlipBillingDto>.Failure("COS not found");
            }

            string? blocker = await JobProgressCalculator.GetBlockerAsync(unitOfWork, customerOrderSlipId, JobProgressCalculator.BillingStage, cancellationToken);
            if (blocker != null)
            {
                return ServiceResult<CustomerOrderSlipBillingDto>.Failure(blocker);
            }

            var existingDraft = await unitOfWork.Billing.GetAsync(
                b => b.CustomerOrderSlipId == customerOrderSlipId && b.Status == MsapConstants.BillingStatus.ForPosting && b.BasicBillingId == null,
                cancellationToken);
            int? draftBillingId = existingDraft?.MsapBillingId;

            var eligibleTickets = customerOrderSlip.DispatchTickets
                .Where(t => t.Status == MsapConstants.DispatchTicketStatus.ForBilling && (t.BillingId == null || t.BillingId == draftBillingId))
                .ToList();
            var sbmaAmounts = SbmaShareCalculator.Allocate(eligibleTickets, true);
            var tickets = eligibleTickets
                .Select(t => new CustomerOrderSlipTicketDto
                {
                    DispatchTicketId = t.DispatchTicketId,
                    DispatchNo = t.DispatchNumber,
                    Tugboat = t.Tugboat.TugboatName,
                    Service = MsapConstants.FormatServiceDisplay(t.Service?.ServiceNumber, t.Service?.ServiceName, t.Tons),
                    Duration = t.TotalHours,
                    ActualHours = t.RawDurationHours,
                    IsCompanyOwned = t.Tugboat.IsCompanyOwned,
                    IsManualTariffRate = t.IsManualTariffRate,
                    IsManualBafRate = t.IsManualBafRate,
                    WaiveBafMinimumHours = t.WaiveBafMinimumHours,
                    DispatchRate = t.DispatchRate,
                    DispatchDiscount = t.DispatchDiscount,
                    DispatchNetAmount = t.DispatchNetRevenue,
                    DispatchAmount = t.DispatchBillingAmount,
                    DispatchChargeType = t.DispatchChargeType ?? string.Empty,
                    BAFRate = t.BAFRate,
                    BAFDiscount = t.BAFDiscount,
                    BAFChargeType = t.BAFChargeType ?? string.Empty,
                    BafNetAmount = t.BAFNetRevenue,
                    BAFAmount = t.BAFBillingAmount,
                    TotalAmount = t.TotalBilling,
                    SbmaShareIfEnabled = sbmaAmounts.GetValueOrDefault(t.DispatchTicketId),
                    Port = t.Terminal?.Port?.PortName,
                    Terminal = t.Terminal?.TerminalName
                }).ToList();

            var activeTickets = customerOrderSlip.DispatchTickets
                .Where(t => t.Status != MsapConstants.DispatchTicketStatus.Deleted)
                .ToList();
            var schedule = await unitOfWork.VesselSchedule.GetAsync(s => s.CustomerOrderSlipId == customerOrderSlipId, cancellationToken);
            return ServiceResult<CustomerOrderSlipBillingDto>.Success(new CustomerOrderSlipBillingDto
            {
                Header = new CustomerOrderSlipHeaderDto
                {
                    CustomerOrderSlipNumber = customerOrderSlip.CustomerOrderSlipNumber,
                    VesselName = customerOrderSlip.Vessel.VesselName,
                    PortName = customerOrderSlip.Port.PortName,
                    TerminalName = customerOrderSlip.Terminal.TerminalName,
                    ServiceStart = activeTickets.Count > 0 ? activeTickets.Min(t => t.DateLeft) : null,
                    ServiceEnd = activeTickets.Count > 0 ? activeTickets.Max(t => t.DateArrived) : null,
                    CosDiscountPercent = schedule?.CosDiscountPercent,
                    SkipCosDiscount = schedule?.SkipCosDiscount ?? false,
                    SbmaEnabled = schedule?.SbmaEnabled,
                    IsIoc = schedule?.IsIoc ?? customerOrderSlip.Terminal.IsIoc,
                    HasSchedule = schedule != null,
                    VesselId = customerOrderSlip.VesselId,
                    PortId = customerOrderSlip.PortId,
                    TerminalId = customerOrderSlip.TerminalId,
                    VoyageNumber = customerOrderSlip.VoyageNumber,
                    COSNumber = customerOrderSlip.CustomerOrderSlipNumber
                },
                Tickets = tickets
            });
        }

        public async Task<Billing> PopulateTicketListsAsync(Billing model, CancellationToken cancellationToken)
        {
            model.ToBillDispatchTickets = await unitOfWork.Billing
                .GetToBillDispatchTicketListAsync(model.MsapBillingId, cancellationToken);

            model.PaidDispatchTickets = await unitOfWork.Billing
                .GetPaidDispatchTicketsAsync(model.MsapBillingId, cancellationToken);

            model.UniqueTugboats = await unitOfWork.Billing
                .GetUniqueTugboatsListAsync(model.MsapBillingId, cancellationToken);

            unitOfWork.Billing.ProcessAddress(model, cancellationToken);
            return model;
        }

        public async Task<Billing> PopulateBillingSelectListsAsync(Billing model, CancellationToken cancellationToken)
        {
            model.PaymentTerms = await unitOfWork.Terms.GetTermsListAsyncByCode(cancellationToken);
            model.Vessels = await unitOfWork.Vessel.GetMsapVesselsSelectList(cancellationToken);
            model.Ports = await unitOfWork.Port.GetMsapPortsSelectList(cancellationToken);
            model.Customers = await unitOfWork.Billing.GetMsapCustomersWithBillablesSelectList(model.CustomerId, "", cancellationToken);

            if (model.PortId != 0)
            {
                model.Terminals = await unitOfWork.Terminal.GetMsapTerminalsSelectList(model.PortId, cancellationToken);
            }

            return model;
        }

        public async Task<ServiceResult<object>> GetCustomerDetailsAsync(int customerId, CancellationToken cancellationToken)
        {
            var customer = await unitOfWork.Customer.GetAsync(c => c.CustomerId == customerId, cancellationToken);
            if (customer == null)
            {
                return ServiceResult<object>.Failure("Customer not found.", ServiceResultStatus.NotFound);
            }

            var principals = await unitOfWork.Principal.GetAllAsync(p => p.CustomerId == customerId, cancellationToken);
            var hasPrincipal = principals.Any();

            return ServiceResult<object>.Success(new
            {
                value = customer.CustomerId,
                name = customer.CustomerName,
                address = customer.CustomerAddress,
                tinNo = customer.CustomerTin,
                terms = customer.CustomerTerms,
                vatType = customer.VatType,
                isUndoc = customer.Type,
                businessStyle = customer.BusinessStyle ?? "-",
                withholdingTax = customer.WithHoldingTax,
                withholdingVat = customer.WithHoldingVat,
                isVatInclusive = customer.IsVatInclusive,
                printDiscount = customer.PrintDiscount,
                hasPrincipal
            });
        }

        public async Task<List<object>> GetPrincipalsByCustomerAsync(int customerId, CancellationToken cancellationToken)
        {
            var principals = await unitOfWork.Principal.GetAllAsync(p => p.CustomerId == customerId && p.IsActive, cancellationToken);
            return principals.Select(p => (object)new
            {
                value = p.PrincipalId,
                name = p.PrincipalName,
                address = p.Address,
                tinNo = p.TIN,
                businessStyle = p.BusinessType,
                terms = p.Terms
            }).ToList();
        }

        public static bool IsUnapprovedDraft(Billing bill)
        {
            return bill.Status == MsapConstants.BillingStatus.ForPosting && bill.AmountPaid == 0 && !bill.IsPaid
                && !bill.CollectionId.HasValue && !bill.ApprovedRevision.HasValue
                && !bill.ApprovedAt.HasValue && string.IsNullOrEmpty(bill.ApprovedByUserId)
                && !bill.UnpostedDate.HasValue && string.IsNullOrEmpty(bill.UnpostedBy);
        }

        private static bool IsReopenedOrFinalized(Billing billing)
        {
            return billing.UnpostedDate.HasValue
                || billing.PeriodStatus is MsapPeriodStatus.Final or MsapPeriodStatus.Adjusted;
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
