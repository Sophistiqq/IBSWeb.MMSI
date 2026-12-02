using System.Text;
using IBS.DataAccess.Data;
using IBS.DataAccess.MSAP.Data;
using IBS.DataAccess.MSAP.Repository;
using IBS.Models;
using IBS.Models.MSAP;
using IBS.Models.MSAP.Enums;
using IBS.Models.MSAP.MasterFile;
using IBS.Models.MSAP.ViewModels;
using IBS.Services.MSAP;
using IBS.Utility.MSAP.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using OfficeOpenXml;

namespace Checks.MSAP
{
    internal static class M1VerificationCheck
    {
        public static async Task RunAsync()
        {
            CheckIbs164ServerCalculations();
            await CheckIbs165NormalizationWorkbookAndCsvAsync();

            var before = await RebuildDatabaseCheck.AuditSourceAsync();
            var database = await TugboatWorkspaceDatabaseCheck.RunAsync();
            var previous = Environment.GetEnvironmentVariable("IBS_REBUILD_TEST_DATABASE");
            try
            {
                Environment.SetEnvironmentVariable("IBS_REBUILD_TEST_DATABASE", database);
                await CheckIbs165And166DatabaseAsync();
            }
            finally
            {
                Environment.SetEnvironmentVariable("IBS_REBUILD_TEST_DATABASE", previous);
            }

            var after = await RebuildDatabaseCheck.AuditSourceAsync();
            Check(before.OrderBy(item => item.Key).SequenceEqual(after.OrderBy(item => item.Key)),
                "Source database changed during M1 verification.");
            Console.WriteLine("PASS: M1 (IBS-164, IBS-165, IBS-166) end-to-end verification passed on isolated clone.");
        }

        private static void CheckIbs164ServerCalculations()
        {
            var twoDecimalTicket = new DispatchTicket
            {
                DispatchRate = 100m,
                BAFRate = 50m,
                TotalHours = 2.03m,
                RawDurationHours = 2.0333m,
                DispatchChargeType = "Per hour",
                BAFChargeType = "Per hour",
                DateLeft = new DateOnly(2026, 11, 1),
                TimeLeft = new TimeOnly(8, 0),
                DateArrived = new DateOnly(2026, 11, 1),
                TimeArrived = new TimeOnly(10, 2)
            };
            ScheduledTicketCharges.ApplyDiscount(twoDecimalTicket, 10m);
            Check(twoDecimalTicket.DispatchBillingAmount == 203.00m
                && twoDecimalTicket.BAFBillingAmount == 101.50m
                && twoDecimalTicket.DispatchNetRevenue == 182.70m
                && twoDecimalTicket.BAFNetRevenue == 91.35m,
                $"IBS-164: expected 2-decimal TotalHours billing (203.00 / 101.50), got {twoDecimalTicket.DispatchBillingAmount} / {twoDecimalTicket.BAFBillingAmount}.");

            var sbma = SbmaShareCalculator.Calculate(twoDecimalTicket, true);
            Check(sbma == 2.03m * 60m * 87.5m, $"SBMA share must use 2-decimal rounded actual hours x 60 x 87.50 (10657.50), got {sbma}.");

            var minHourTicket = new DispatchTicket
            {
                DispatchRate = 100m,
                BAFRate = 50m,
                TotalHours = 0.50m,
                RawDurationHours = 0.50m,
                DispatchChargeType = "Per hour",
                BAFChargeType = "Per hour"
            };
            ScheduledTicketCharges.ApplyDiscount(minHourTicket, 0m);
            Check(minHourTicket.DispatchBillingAmount == 100.00m && minHourTicket.BAFBillingAmount == 50.00m,
                "IBS-164: per-hour billing must enforce 1.00 hour minimum.");

            var syntheticFallback = new DispatchTicket
            {
                DispatchRate = 100m,
                BAFRate = 20m,
                RawDurationHours = 1.25m,
                DispatchChargeType = "Per hour",
                BAFChargeType = "Per move"
            };
            ScheduledTicketCharges.ApplyDiscount(syntheticFallback, 0m);
            Check(syntheticFallback.DispatchBillingAmount == 125.00m && syntheticFallback.BAFBillingAmount == 20.00m,
                "IBS-164: synthetic fallback when TotalHours is omitted must remain compatible.");

            Console.WriteLine("PASS: IBS-164 ApplyDiscount uses 2-decimal TotalHours, preserves 1h min & fallback, and leaves SBMA share untouched.");
        }

        private static async Task CheckIbs165NormalizationWorkbookAndCsvAsync()
        {
            Check(MsapConstants.NormalizeTariffVesselType("l") == MsapConstants.BilledToLocal
                && MsapConstants.NormalizeTariffVesselType("Local") == MsapConstants.BilledToLocal
                && MsapConstants.NormalizeTariffVesselType("f") == MsapConstants.BilledToForeign
                && MsapConstants.NormalizeTariffVesselType("Foreign") == MsapConstants.BilledToForeign
                && MsapConstants.NormalizeTariffVesselType("") == null
                && MsapConstants.NormalizeTariffVesselType("Cargo") == null,
                "IBS-165: NormalizeTariffVesselType failed.");

            Check(MsapConstants.TryNormalizeTariffVesselType("L", out var lNorm) && lNorm == MsapConstants.BilledToLocal
                && MsapConstants.TryNormalizeTariffVesselType("FOREIGN", out var fNorm) && fNorm == MsapConstants.BilledToForeign
                && MsapConstants.TryNormalizeTariffVesselType("  ", out var bNorm) && bNorm == null
                && !MsapConstants.TryNormalizeTariffVesselType("Cargo", out _),
                "IBS-165: TryNormalizeTariffVesselType strict validation failed.");

            var date = new DateOnly(2026, 11, 3);
            var localRow = new RateUploadRowViewModel { CustomerId = 1, PortId = 1, TerminalId = 1, ServiceId = 1, EffectiveDate = date, Amount = 100m, VesselType = "L" };
            var foreignRow = new RateUploadRowViewModel { CustomerId = 1, PortId = 1, TerminalId = 1, ServiceId = 1, EffectiveDate = date, Amount = 200m, VesselType = "F" };
            var genericRow = new RateUploadRowViewModel { CustomerId = 1, PortId = 1, TerminalId = 1, ServiceId = 1, EffectiveDate = date, Amount = 150m, VesselType = null };
            Check(RateUploadService.ValidateRows([localRow, foreignRow, genericRow], RateTableKind.Tariff).Count == 0
                && localRow.VesselType == MsapConstants.BilledToLocal
                && foreignRow.VesselType == MsapConstants.BilledToForeign,
                "IBS-165: Local, Foreign, and Generic tariff rows must coexist on the same date.");

            Check(RateUploadService.ValidateRows([localRow, new RateUploadRowViewModel { CustomerId = 1, PortId = 1, TerminalId = 1, ServiceId = 1, EffectiveDate = date, Amount = 105m, VesselType = "LOCAL" }], RateTableKind.Tariff)
                .Any(e => e.Contains("duplicate")),
                "IBS-165: duplicate same-VesselType tariff rows must be rejected.");

            Check(RateUploadService.ValidateRows([localRow], RateTableKind.BAF).Any(e => e.Contains("BAF rates do not support")),
                "IBS-165: BAF rates must reject non-null VesselType.");

            ExcelPackage.Configure(options => options.Configuration = new ConfigurationBuilder()
                .SetBasePath(Path.GetFullPath("IBSWeb")).AddJsonFile("appsettings.json").Build());

            var exportRows = new List<RateUploadRowViewModel>
            {
                new() { CustomerCode = "0001", CustomerName = "Cust", PortCode = "001", PortName = "Port", TerminalCode = "001", TerminalName = "Term", ServiceCode = "001", ServiceName = "Svc", VesselType = "LOCAL", EffectiveDate = date, Amount = 100m, CreatedBy = "Prep", ApprovalStatus = "Approved" },
                new() { CustomerCode = "0001", CustomerName = "Cust", PortCode = "001", PortName = "Port", TerminalCode = "001", TerminalName = "Term", ServiceCode = "001", ServiceName = "Svc", VesselType = "FOREIGN", EffectiveDate = date, Amount = 200m, CreatedBy = "Prep", ApprovalStatus = "Approved" },
                new() { CustomerCode = "0001", CustomerName = "Cust", PortCode = "001", PortName = "Port", TerminalCode = "001", TerminalName = "Term", ServiceCode = "001", ServiceName = "Svc", VesselType = null, EffectiveDate = date, Amount = 150m, CreatedBy = "Prep", ApprovalStatus = "Approved" }
            };
            var currentBytes = await RateUploadWorkbook.WriteAsync(exportRows, RateTableKind.Tariff, false, default);
            var (roundTripRows, roundTripErrors) = await RateUploadWorkbook.ReadAsync(new MemoryStream(currentBytes), RateTableKind.Tariff, default);
            Check(roundTripErrors.Count == 0 && roundTripRows.Count == 3
                && roundTripRows[0].VesselType == MsapConstants.BilledToLocal
                && roundTripRows[1].VesselType == MsapConstants.BilledToForeign
                && roundTripRows[2].VesselType == null,
                "IBS-165: Tariff workbook export/import must round-trip Local, Foreign, and Generic VesselType.");

            var historyBytes = await RateUploadWorkbook.WriteAsync(exportRows, RateTableKind.Tariff, true, default);
            using (var histPkg = new ExcelPackage(new MemoryStream(historyBytes)))
            {
                var sheet = histPkg.Workbook.Worksheets[0];
                Check(sheet.Cells[1, 10].Text == "TariffAmount"
                    && sheet.Cells[2, 11].Text == "Prep"
                    && sheet.Cells[2, 14].Text == "Approved"
                    && sheet.Cells[1, 15].Text == "VesselType"
                    && sheet.Cells[2, 15].Text == "Local",
                    "IBS-165: History tariff export must preserve cols 11-14 and append VesselType at col 15.");
            }

            var csvBytes = Encoding.UTF8.GetBytes("DATE,CUSTNO,PORT,TERMINAL,SERVICE,DISPATCH,BAF,TYPE\n2026-11-03,0015,001,001-002,003,1000.00,250.00,L\n2026-11-03,0015,001,001-002,003,2000.00,250.00,F\n");
            var csvRows = await MasterFileImportCsv.ReadAsync(new FormFile(new MemoryStream(csvBytes), 0, csvBytes.Length, "Files", "tariff.csv"), default);
            Check(csvRows.Count == 2 && csvRows[0].Text("TYPE") == "L" && csvRows[1].Text("TYPE") == "F",
                "IBS-165: tariff.csv TYPE parsing failed.");

            Console.WriteLine("PASS: IBS-165 normalization, validation, workbook round-trip, and tariff.csv TYPE parsing verified.");
        }

        private static async Task CheckIbs165And166DatabaseAsync()
        {
            var connection = TugboatOwnerCheck.TestConnection();
            await using var db = new MsapDbContext(new DbContextOptionsBuilder<MsapDbContext>()
                .UseNpgsql(connection, pg => pg.MigrationsHistoryTable("__EFMigrationsHistory", "msap")).Options);
            await db.Database.MigrateAsync();
            Check(!db.Database.HasPendingModelChanges(), "IBS-165: MsapDbContext has pending model changes.");

            await using var shared = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connection).Options);
            var work = new UnitOfWork(db, shared);
            var rates = new RateUploadService(db, work);
            var schedules = new VesselScheduleService(work, new CustomerOrderSlipService(work, NullLogger<CustomerOrderSlipService>.Instance), NullLogger<VesselScheduleService>.Instance);

            var customer = await db.Customers.FirstAsync(c => c.Company == MsapConstants.Company_MMSI);
            var terminal = await db.MsapTerminals.FirstAsync();
            var tug = await db.MsapTugboats.FirstAsync();
            var actor = new ApplicationUser { Id = "m1-check-actor", UserName = "m1-check-actor", Name = "M1 Verifier", IsActive = true, Department = "MIS" };
            var vtService = new Service { ServiceNumber = "M1V", ServiceName = "M1 VesselType Service" };
            var localVessel = new Vessel { VesselNumber = "M1VL", VesselName = "M1 Local Vessel", VesselType = MsapConstants.BilledToLocal };
            var foreignVessel = new Vessel { VesselNumber = "M1VF", VesselName = "M1 Foreign Vessel", VesselType = MsapConstants.BilledToForeign };
            var wateringService = await db.MsapServices.FirstOrDefaultAsync(s => s.ServiceNumber == MsapConstants.WateringServiceNumber)
                ?? new Service { ServiceNumber = MsapConstants.WateringServiceNumber, ServiceName = "WATERING" };
            if (wateringService.ServiceId == 0)
            {
                db.MsapServices.Add(wateringService);
            }
            db.AddRange(actor, vtService, localVessel, foreignVessel);
            await db.SaveChangesAsync();

            // 1. IBS-165 DB coexistence, exact-match priority over newer generic, fallback, export, combined mode, and NULLS NOT DISTINCT
            var d1 = new DateOnly(2026, 11, 3);
            var d2 = new DateOnly(2026, 11, 10);
            var draft = new RateEditorViewModel
            {
                Kind = RateTableKind.Tariff,
                Rows =
                [
                    new RateUploadRowViewModel { CustomerId = customer.CustomerId, PortId = terminal.PortId, TerminalId = terminal.TerminalId, ServiceId = vtService.ServiceId, EffectiveDate = d1, Amount = 1000m, VesselType = "LOCAL" },
                    new RateUploadRowViewModel { CustomerId = customer.CustomerId, PortId = terminal.PortId, TerminalId = terminal.TerminalId, ServiceId = vtService.ServiceId, EffectiveDate = d1, Amount = 2000m, VesselType = "FOREIGN" },
                    new RateUploadRowViewModel { CustomerId = customer.CustomerId, PortId = terminal.PortId, TerminalId = terminal.TerminalId, ServiceId = vtService.ServiceId, EffectiveDate = d2, Amount = 1500m, VesselType = null }
                ]
            };
            var draftResult = await rates.SaveDraftAsync(draft, actor.Id, default);
            Check(draftResult.IsSuccess
                && (await rates.SaveAsync(draftResult.Data, actor.Id, false, [1, 2, 3], default)).IsSuccess
                && (await rates.ApproveAsync(draftResult.Data, actor.Id, default)).IsSuccess,
                "IBS-165: Tariff draft/submit/approve with Local, Foreign, and Generic failed.");

            var bafDraft = new RateEditorViewModel
            {
                Kind = RateTableKind.BAF,
                Rows = [new RateUploadRowViewModel { CustomerId = customer.CustomerId, PortId = terminal.PortId, TerminalId = terminal.TerminalId, ServiceId = vtService.ServiceId, EffectiveDate = d2, Amount = 300m }]
            };
            var bafSaved = await rates.SaveDraftAsync(bafDraft, actor.Id, default);
            Check(bafSaved.IsSuccess
                && (await rates.SaveAsync(bafSaved.Data, actor.Id, false, [1], default)).IsSuccess
                && (await rates.ApproveAsync(bafSaved.Data, actor.Id, default)).IsSuccess,
                "IBS-165: BAF draft/submit/approve failed.");

            var localWin = await work.TariffTable.GetApplicableRateAsync(customer.CustomerId, terminal.TerminalId, vtService.ServiceId, d2.AddDays(1), default, "LOCAL");
            var foreignWin = await work.TariffTable.GetApplicableRateAsync(customer.CustomerId, terminal.TerminalId, vtService.ServiceId, d1, default, "Foreign");
            var cargoFallback = await work.TariffTable.GetApplicableRateAsync(customer.CustomerId, terminal.TerminalId, vtService.ServiceId, d2.AddDays(1), default, "Cargo");
            Check(localWin?.Dispatch == 1000m && localWin.VesselType == MsapConstants.BilledToLocal,
                $"IBS-165: expected older exact LOCAL rate (1000) to outrank newer generic (1500), got {localWin?.Dispatch} ({localWin?.VesselType}).");
            Check(foreignWin?.Dispatch == 2000m && foreignWin.VesselType == MsapConstants.BilledToForeign,
                "IBS-165: expected exact FOREIGN rate (2000).");
            Check(cargoFallback?.Dispatch == 1500m && cargoFallback.VesselType == null,
                "IBS-165: expected free-text VesselType ('Cargo') to fall back to generic rate (1500).");

            var exported = (await work.TariffTable.GetRatesForExportAsync(null, d2.AddDays(1), default))
                .Where(r => r.ServiceId == vtService.ServiceId).ToList();
            Check(exported.Count == 3 && exported.Any(r => r.VesselType == "LOCAL") && exported.Any(r => r.VesselType == "FOREIGN") && exported.Any(r => r.VesselType == null),
                "IBS-165: GetRatesForExportAsync dropped one of Local/Foreign/Generic.");

            var editor = await rates.GetEditorAsync(RateTableKind.Tariff, d2, null, actor.Id, default, mode: "combined");
            var combinedForVt = editor!.CombinedRows.Where(r => r.ServiceId == vtService.ServiceId).ToList();
            Check(combinedForVt.Count == 3 && combinedForVt.All(r => r.BafAmount == 300m && !r.IsPendingBaf),
                "IBS-165: Combined editor must list Local, Foreign, and Generic rows with shared BAF populated.");

            // Verify NULLS NOT DISTINCT rejects duplicate null VesselType on the same date
            db.MsapTariffRates.Add(new TariffRate
            {
                CustomerId = customer.CustomerId, PortId = terminal.PortId, TerminalId = terminal.TerminalId,
                ServiceId = vtService.ServiceId, AsOfDate = d2, VesselType = null, Dispatch = 999m
            });
            var dupNullBlocked = false;
            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                dupNullBlocked = true;
            }
            db.ChangeTracker.Clear();
            Check(dupNullBlocked, "IBS-165: Unique index with NULLS NOT DISTINCT must reject duplicate null VesselType on same date.");

            // 2. IBS-166 Watering (014) schedule approval without pending rate, while non-watering without rate still blocks
            var wateringSchedule = new VesselSchedule
            {
                CustomerId = customer.CustomerId,
                PortId = terminal.PortId,
                TerminalId = terminal.TerminalId,
                VesselId = localVessel.VesselId,
                VoyageNumber = "M1-WATER-1",
                Status = MsapConstants.VesselScheduleStatus.Tentative,
                PlannedStart = new DateTime(2026, 12, 5, 8, 0, 0),
                PlannedEnd = new DateTime(2026, 12, 5, 10, 0, 0),
                AssignedTugboatIds = $"[{tug.TugboatId}]",
                CreatedBy = actor.UserName,
                CreatedDate = new DateTime(2026, 12, 5, 7, 0, 0),
                ServiceEntries =
                [
                    new VesselScheduleServiceEntry
                    {
                        TugboatId = tug.TugboatId,
                        ServiceId = wateringService.ServiceId,
                        TariffBasis = TariffChargeBasis.PerHour,
                        BafMethod = BafCalculationMethod.PerHour
                    }
                ]
            };
            db.MsapVesselSchedules.Add(wateringSchedule);
            await db.SaveChangesAsync();

            var loadedWatering = await work.VesselSchedule.GetScheduleWithDetailsAsync(wateringSchedule.VesselScheduleId, default);
            var captures = await rates.GetScheduleCapturesAsync(loadedWatering!, default);
            var rateSetup = await rates.GetScheduleRateSetupAsync(loadedWatering!, captures, default);
            var wateringEditor = await rates.GetEditorAsync(RateTableKind.Tariff, new DateOnly(2026, 12, 5), null, actor.Id, default, scheduleId: wateringSchedule.VesselScheduleId, mode: "combined");
            Check(captures.Count == 0 && rateSetup.PendingCount == 0 && rateSetup.Items.Count == 0,
                "IBS-166: Watering (014) schedule must have zero captures and zero pending rates.");
            Check(!wateringEditor!.CombinedRows.Any(r => r.ServiceId == wateringService.ServiceId && (r.IsPendingTariff || r.IsPendingBaf)),
                "IBS-166: Rate editor must not flag Watering (014) as pending.");

            var (confirmRes, ack) = await rates.ConfirmScheduleAsync(schedules, wateringSchedule.VesselScheduleId,
                wateringSchedule.CreatedDate, true, null, actor.UserName!, actor.Id, default);
            Check(ack == null && confirmRes.IsSuccess && confirmRes.Data > 0,
                $"IBS-166: Watering (014) schedule Confirm failed: {confirmRes.Message}");

            var missingService = new Service { ServiceNumber = "M1M", ServiceName = "M1 Missing Service" };
            db.MsapServices.Add(missingService);
            await db.SaveChangesAsync();
            var blockedSchedule = new VesselSchedule
            {
                CustomerId = customer.CustomerId,
                PortId = terminal.PortId,
                TerminalId = terminal.TerminalId,
                VesselId = localVessel.VesselId,
                VoyageNumber = "M1-BLOCK-1",
                Status = MsapConstants.VesselScheduleStatus.Tentative,
                PlannedStart = new DateTime(2026, 12, 6, 8, 0, 0),
                PlannedEnd = new DateTime(2026, 12, 6, 10, 0, 0),
                AssignedTugboatIds = $"[{tug.TugboatId}]",
                CreatedBy = actor.UserName,
                CreatedDate = new DateTime(2026, 12, 6, 7, 0, 0),
                ServiceEntries =
                [
                    new VesselScheduleServiceEntry { TugboatId = tug.TugboatId, ServiceId = wateringService.ServiceId },
                    new VesselScheduleServiceEntry { TugboatId = tug.TugboatId, ServiceId = missingService.ServiceId }
                ]
            };
            db.MsapVesselSchedules.Add(blockedSchedule);
            await db.SaveChangesAsync();
            var (blockedAckRes, blockedAck) = await rates.ConfirmScheduleAsync(schedules, blockedSchedule.VesselScheduleId,
                blockedSchedule.CreatedDate, true, null, actor.UserName!, actor.Id, default);
            var blockedRes = blockedAck != null
                ? (await rates.ConfirmScheduleAsync(schedules, blockedSchedule.VesselScheduleId,
                    blockedSchedule.CreatedDate, true, blockedAck, actor.UserName!, actor.Id, default)).Result
                : blockedAckRes;
            Check(!blockedRes.IsSuccess && blockedRes.Message!.Contains("M1 Missing Service"),
                $"IBS-166: Non-watering missing rate must still block approval, got: {blockedRes.Message}");

            Console.WriteLine("PASS: IBS-165 DB uniqueness/resolution/export/combined-mode and IBS-166 Watering (014) schedule approval verified.");
        }

        private static void Check(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }
    }
}
