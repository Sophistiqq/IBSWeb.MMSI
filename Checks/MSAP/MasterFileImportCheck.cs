using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using IBS.DataAccess.MSAP.Data;
using IBS.Models.MSAP;
using IBS.Models.MSAP.MasterFile;
using IBS.Models.MSAP.ViewModels;
using IBS.Services.MSAP;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OfficeOpenXml;

namespace Checks.MSAP
{
    internal static class MasterFileImportCheck
    {
        public static async Task RunAsync()
        {
            Check(MasterFileImportCsv.Kind("services.csv") == "services" && MasterFileImportCsv.Kind("SERVICE.CSV") == "services", "Service aliases failed.");
            Check(MasterFileImportCsv.Kind("tariff.csv") == "tariff", "Tariff migration staging was disabled.");
            foreach (string file in new[] { "billing.csv", "collection.csv", "dispatch.csv", "userfile.csv", "useraccess.csv", "customer-backup.csv" })
            {
                Check(MasterFileImportCsv.Kind(file) == null, $"Unsupported file accepted: {file}");
            }
            var principalColumns = MasterFileImportColumns.For("principal");
            Check(principalColumns.Any(column => column.Key == "AGENT")
                && principalColumns.Any(column => column.Key == "ADDRESS" && column.Label == "Address")
                && !principalColumns.Any(column => new[] { "ADDRESS1", "ADDRESS2", "ADDRESS3", "LANDLINE1", "LANDLINE2", "MOBILE1", "MOBILE2" }.Contains(column.Key)),
                "Principal template must retain customer linkage and omit retired fields.");
            foreach (string headers in new[] { "AGENT,NUMBER,NAME,ADDRESS,TIN,TERMS,VATABLE,ACTIVE", "Customer code,Principal code,Principal name,Address,TIN,Payment term days,VAT registered,Active", "AGENT,NUMBER,NAME,ADDRESS1,TIN,TERMS,VATABLE,ACTIVE", "Customer code,Principal code,Principal name,Address line 1,TIN,Payment term days,VAT registered,Active" })
            {
                var principals = await ReadAsync("principal.csv", headers + "\n0015,0001,Principal,Harbor Road,123,0,True,True\n");
                Check(principals.Single().Code("AGENT", 4) == "0015" && principals.Single().Text("ADDRESS") == "Harbor Road",
                    "Principal CSV must accept current headers without retired address columns.");
            }
            foreach (string headers in new[] { "AGENT,NUMBER,NAME,ADDRESS1,ADDRESS2,ADDRESS3,TIN,TERMS,VATABLE,ACTIVE", "Customer code,Principal code,Principal name,Address line 1,Address line 2,Address line 3,TIN,Payment term days,VAT registered,Active" })
            {
                var principals = await ReadAsync("principal.csv", headers + "\n0015,0001,Principal,Harbor Road,City,Country,123,0,True,True\n");
                Check(principals.Single().Text("ADDRESS") == "Harbor Road City Country"
                    && !principals.Single().Fields.ContainsKey("ADDRESS1")
                    && !principals.Single().Fields.ContainsKey("ADDRESS2") && !principals.Single().Fields.ContainsKey("ADDRESS3"),
                    "Legacy Principal address lines must merge into the current field without leaving duplicate source lines.");
            }
            var principalAddress = new MasterFileImportCsv.Row(2, new Dictionary<string, string> { ["ADDRESS2"] = "Retired address" });
            Check(MasterFileImportColumns.Missing(principalColumns.Single(column => column.Key == "ADDRESS"), principalAddress, "principal"),
                "Retired principal address fields must not satisfy billing address validation.");
            var customerColumns = MasterFileImportColumns.For("customer");
            Check(customerColumns.Any(column => column.Key == "NUMBER" && column.Label == "Customer code")
                && customerColumns.Any(column => column.Key == "ADDRESS" && column.Label == "Address")
                && customerColumns.Any(column => column.Key == "VATTYPE" && column.Label == "VAT type")
                && !customerColumns.Any(column => new[] { "ADDRESS1", "ADDRESS2", "ADDRESS3", "VATABLE", "RECID" }.Contains(column.Key)),
                "Customer template must expose single Address, keep Customer code, and omit legacy Address lines, VATABLE, and RECID.");
            var rows = await ReadAsync("customer.csv", "RECID,NUMBER,NAME,ADDRESS1,ADDRESS2,ADDRESS3,TIN,TERMS,VATABLE,ACTIVE\n1,0015,Example,One-Harbor Road,Pier 2,Manila,---,3,False,True\n2,0016,Vatable Co,Harbor Ave,,,123,0,True,True\n");
            var row = rows[0];
            var vatableRow = rows[1];
            var friendly = await ReadAsync("port.csv", "Legacy source ID (optional),Port code,Port name\n1,001,Batangas\n");
            Check(friendly.Single().Code("NUMBER", 3) == "001" && friendly.Single().Required("NAME") == "Batangas", "Readable export headers cannot be reused as CSV.");
            Check(row.Code("NUMBER", 4) == "0015" && !row.Flag("VATABLE") && row.Flag("ACTIVE"), "Codes or explicit flags changed.");
            Check(row.PaymentTerms() == "3D" && row.Text("TIN") == string.Empty && row.Text("ADDRESS") == "One-Harbor Road Pier 2 Manila"
                && !row.Fields.ContainsKey("ADDRESS1") && !row.Fields.ContainsKey("ADDRESS2") && !row.Fields.ContainsKey("ADDRESS3"),
                "Terms, missing TIN or concatenated Customer address corrupted.");
            Check(vatableRow.Text("VATTYPE") == "Vatable" && row.Text("VATTYPE") == string.Empty,
                "Legacy VATABLE=True must populate VATTYPE=Vatable while leaving VATABLE=False blank for confirmation.");
            Check(MasterFileImportColumns.Kinds.All(kind => MasterFileImportColumns.For(kind).All(column => column.Key != "RECID")),
                "All master templates and exports must omit RECID.");
            Check(MasterFileImportCsv.NormalizeTin("010-337-786-000") == "010-337-786-00000"
                && MasterFileImportCsv.NormalizeTin("010-337-786-001") == "010-337-786-00001"
                && MasterFileImportCsv.NormalizeTin("010-337-786") == "010-337-786-00000"
                && MasterFileImportCsv.NormalizeTin("009-568-273-") == "009-568-273-00000"
                && MasterFileImportCsv.NormalizeTin("010-337-786-00000") == "010-337-786-00000"
                && MasterFileImportCsv.NormalizeTin("010-33-786-000") == "010-33-786-000"
                && MasterFileImportCsv.NormalizeTin("") == "",
                "TIN normalization must pad valid 9-digit prefixes to 5-digit branch codes without inventing invalid TINs.");
            var masked = new MasterFileImportCsv.Row(2, new Dictionary<string, string> { ["TIN"] = "----   -   -", ["ALT"] = "-   -   -" });
            Check(masked.Text("TIN") == string.Empty && masked.Text("ALT") == string.Empty,
                "VFP spaced-dash masks must be treated as blank.");
            var tugboats = await ReadAsync("tugboat.csv", "RECID,NUMBER,NAME,COMPANYOWN,OWNER\n1,001,AMATA MARU,True,000\n2,005,DINAGAT,,002\n");
            var tariffTypes = await ReadAsync("tariff.csv", "DATE,CUSTNO,PORT,TERMINAL,SERVICE,DISPATCH,BAF,TYPE\n2026-01-01,0015,001,001-002,003,1000.00,250.00,L\n2026-01-01,0015,001,001-002,003,2000.00,250.00,F\n");
            Check(tariffTypes.Count == 2 && tariffTypes[0].Text("TYPE") == "L" && tariffTypes[1].Text("TYPE") == "F",
                "IBS-165: tariff.csv must parse TYPE column for L/F rows.");
            Check(MasterFileImportColumns.For("tugboat").All(column => column.Key is not ("COMPANYOWN" or "RECID" or "PORT"))
                && MasterFileImportColumns.For("tariff").All(column => column.Key is not ("VESSEL" or "RECID"))
                && MasterFileImportColumns.For("tariff").Any(column => column.Key == "TYPE" && !column.Required)
                && tugboats[0].Text("OWNER") == string.Empty && !tugboats[0].Fields.ContainsKey("COMPANYOWN")
                && tugboats[1].Code("OWNER", 3) == "002" && !tugboats[1].Fields.ContainsKey("COMPANYOWN"),
                "Tugboat import must omit COMPANYOWN/PORT/RECID, Tariff must support optional TYPE and omit VESSEL/RECID, and blank COMPANYOWN with an external owner must be accepted.");
            var empty = new MasterFileImportCsv.Row(2, new Dictionary<string, string> { ["VATABLE"] = "", ["COMPANYOWN"] = "", ["TERMS"] = "", ["NUMBER"] = "001-002" });
            MustReject(() => empty.Flag("VATABLE"));
            MustReject(() => empty.Flag("COMPANYOWN"));
            MustReject(() => empty.PaymentTerms());
            Check(empty.TerminalCode() == ("001", "002"), "Terminal composite key was not preserved.");
            var original = new MasterFileImportDocument { Kind = "customer", FileName = "customer.csv", Columns = MasterFileImportColumns.For("customer"),
                Rows = [new MasterFileImportRow { Row = 2, Fields = new Dictionary<string, string> { ["NUMBER"] = "0015", ["WHT"] = "", ["CREATEDBY"] = "legacy" } }] };
            var edit = new MasterFileImportDocument { Kind = "customer", FileName = "customer.csv",
                Rows = [new MasterFileImportRow { Row = 2, Fields = new Dictionary<string, string> { ["NUMBER"] = "0015", ["WHT"] = "False", ["CREATEDBY"] = "legacy" } }] };
            MasterFileImportService.ApplyEdits([original], [edit]);
            Check(original.Rows[0].Fields["WHT"] == "False", "An explicit false correction was lost.");
            edit.Rows[0].Fields["CREATEDBY"] = "forged";
            MustReject(() => MasterFileImportService.ApplyEdits([original], [edit]));
            edit.Rows[0].Fields["CREATEDBY"] = "legacy";
            edit.Rows[0].Row = 99;
            MustReject(() => MasterFileImportService.ApplyEdits([original], [edit]));
            original.Rows[0].Fields["NAME"] = "=1+1";
            ExcelPackage.Configure(options => options.Configuration = new ConfigurationBuilder()
                .SetBasePath(Path.GetFullPath("IBSWeb")).AddJsonFile("appsettings.json").Build());
            using (var workbook = new ExcelPackage(new MemoryStream(await MasterFileImportWorkbook.WriteAsync([original], default))))
            {
                Check(workbook.Workbook.Worksheets["customer"].Cells[1, 1].Text == "Customer code"
                    && workbook.Workbook.Worksheets["customer"].Cells[2, 1].Text == "0015", "Clean export lost readable headers or leading zeros.");
                Check(string.IsNullOrEmpty(workbook.Workbook.Worksheets["customer"].Cells[2, 1].Formula), "Export interpreted a source value as a formula.");
                Check(workbook.Workbook.Worksheets["customer"].Cells[2, 2].Text == "=1+1"
                    && string.IsNullOrEmpty(workbook.Workbook.Worksheets["customer"].Cells[2, 2].Formula), "Source text became an executable spreadsheet formula.");
            }
            using (var template = new ExcelPackage(new MemoryStream(await MasterFileImportWorkbook.WriteAsync(null, default))))
            {
                Check(template.Workbook.Worksheets["tariff"].Cells[1, 6].Text == "Tariff amount", "Template omits migration rate headers.");
                var principalValues = new Dictionary<string, string>
                {
                    ["AGENT"] = "0015", ["NUMBER"] = "0001", ["NAME"] = "Principal", ["ADDRESS"] = "Harbor Road",
                    ["TIN"] = "123", ["TERMS"] = "0", ["VATABLE"] = "True", ["ACTIVE"] = "True"
                };
                for (int index = 0; index < principalColumns.Count; index++)
                {
                    template.Workbook.Worksheets["principal"].Cells[2, index + 1].Value = principalValues.GetValueOrDefault(principalColumns[index].Key);
                }
                await using var principalWorkbook = new MemoryStream(await template.GetAsByteArrayAsync());
                var principalSheets = await MasterFileImportWorkbook.ReadAsync(
                    new FormFile(principalWorkbook, 0, principalWorkbook.Length, "Files", "principal.xlsx"), default);
                Check(principalSheets.Single().Kind == "principal" && principalSheets.Single().Rows.Single().Code("AGENT", 4) == "0015",
                    "Populated Principal template must round-trip without retired address columns.");
            }
            var originalForCorrections = new MasterFileImportDocument { Kind = "customer", FileName = "customer.csv", Columns = MasterFileImportColumns.For("customer"),
                Rows = [new MasterFileImportRow { Row = 2, Fields = new Dictionary<string, string> { ["NUMBER"] = "0015", ["NAME"] = "=1+1", ["WHT"] = "" } }] };
            var review = new MasterFileImportViewModel
            {
                Documents = [originalForCorrections],
                Errors = ["customer.csv, row 2: WHT must be confirmed."],
                Items = [new MasterFileImportItem { FileName = "customer.csv", Row = 2, Action = "Invalid", Changes = "WHT must be confirmed." }],
                Availability = [new MasterFileImportAvailability { File = "port.csv", StoredRows = 12 }]
            };
            byte[] correctionBytes = await MasterFileImportWorkbook.WriteAsync(review.Documents, default, review);
            using (var corrections = new ExcelPackage(new MemoryStream(correctionBytes)))
            {
                var customer = corrections.Workbook.Worksheets["customer"];
                int whtColumn = MasterFileImportColumns.For("customer").FindIndex(column => column.Key == "WHT") + 1;
                int tinColumn = MasterFileImportColumns.For("customer").FindIndex(column => column.Key == "TIN") + 1;
                Check(customer.Cells[2, whtColumn].Comment != null && customer.Cells[2, whtColumn].Comment.AutoFit
                    && customer.Cells[2, whtColumn].Text == "",
                    "Missing withholding was not annotated with AutoFit or was silently defaulted.");
                Check(customer.Cells[2, tinColumn].Comment != null
                    && customer.Cells[2, tinColumn].Comment.Text.Contains("Not supplied.\nConfirm the registered TIN/branch"),
                    "TIN note must be separated line by line.");
                Check(customer.Row(2).Height is >= 20 and <= 120,
                    "Correction row height must stay compact.");
                Check(customer.Cells[2, customer.Dimension.End.Column].Text.Contains("WHT")
                    && corrections.Workbook.Worksheets["Issues"].Dimension.End.Row > 1, "Correction report lost row notes or issues.");
                Check(corrections.Workbook.Worksheets["File status"].Cells[4, 4].Text.Contains("already exist"),
                    "Unselected existing masters were reported as absent.");
                customer.Cells[2, whtColumn].Value = "False";
                corrections.Workbook.Worksheets.Add("port").Cells[1, 1].Value = "Port code";
                corrections.Workbook.Worksheets["port"].Cells[2, 1].Style.Numberformat.Format = "@";
                byte[] completed = await corrections.GetAsByteArrayAsync();
                using var stream = new MemoryStream(completed);
                var returned = await MasterFileImportWorkbook.ReadAsync(new FormFile(stream, 0, stream.Length, "Files", "completed.xlsx"), default);
                Check(returned.Count == 1 && returned[0].Kind == "customer"
                    && returned[0].Rows[0].Code("NUMBER", 4) == "0015" && !returned[0].Rows[0].Flag("WHT")
                    && !returned[0].Rows[0].Fields.ContainsKey("Correction notes"), "Returned workbook lost corrections or imported report notes.");
                customer.Cells[2, 2].Formula = "1+1";
                byte[] formulaBytes = await corrections.GetAsByteArrayAsync();
                using var formulaStream = new MemoryStream(formulaBytes);
                bool rejected = false;
                try
                {
                    await MasterFileImportWorkbook.ReadAsync(new FormFile(formulaStream, 0, formulaStream.Length, "Files", "formula.xlsx"), default);
                }
                catch (InvalidDataException)
                {
                    rejected = true;
                }
                Check(rejected, "Returned workbook accepted executable formulas.");
            }
            foreach (string malformed in new[] { "RECID,NUMBER\n1,001\n", "RECID,NUMBER,DESC,DESC\n1,001,A,B\n", "RECID,NUMBER,DESC\n1,001,A,EXTRA\n" })
            {
                try
                {
                    await ReadAsync("services.csv", malformed);
                    throw new InvalidOperationException("Invalid CSV was accepted.");
                }
                catch (Exception ex) when (ex is InvalidDataException or CsvHelper.CsvHelperException)
                {
                }
            }
            using var db = new MsapDbContext(new DbContextOptionsBuilder<MsapDbContext>().UseNpgsql("Host=localhost;Database=unused").Options);
            Check(db.Model.FindEntityType(typeof(Port))!.FindProperty("HasSBMA") == null
                && MasterFileImportColumns.For("port").All(column => column.Key != "SBMA")
                && db.Model.FindEntityType(typeof(IBS.Models.MSAP.VesselSchedule))!.FindProperty("SbmaEnabled") != null,
                "SBMA must be controlled by the schedule, not the port master.");
            Check(db.Model.FindEntityType(typeof(BankAccount))!.GetTableName() == "bank_accounts"
                && db.Model.FindEntityType(typeof(Terms))!.GetTableName() == "terms", "Import transaction lock table names no longer match EF mapping.");

            Check(!db.Database.HasPendingModelChanges(), "MSAP migration snapshot does not match the current model.");
            Check(db.Model.FindEntityType(typeof(Principal))!.FindProperty("Address")?.GetColumnName() == "address"
                && db.Model.FindEntityType(typeof(Principal))!.FindProperty("Address1") == null,
                "Principal must map one Address property to the address column.");
            Check(new[] { "Address1", "Address2", "Address3" }.All(property => db.Model.FindEntityType(typeof(Customer))!.FindProperty(property) == null),
                "Customer must not retain legacy Address1/2/3 columns.");
            Check(new[] { typeof(Customer), typeof(Port), typeof(Principal), typeof(Service), typeof(Terminal), typeof(Tugboat), typeof(TugboatOwner), typeof(TugMaster), typeof(Vessel) }
                .All(entityType => db.Model.FindEntityType(entityType)!.FindProperty("MsapRecId") == null),
                "Legacy MsapRecId columns must be removed from MSAP master entities.");
            var migrator = db.GetService<IMigrator>();
            string[] migrations = db.Database.GetMigrations().ToArray();
            int cleanup = Array.FindIndex(migrations, migration => migration.EndsWith("_DropLegacyMsapRecIdAndCustomerAddressLines", StringComparison.Ordinal));
            Check(cleanup > 0, "Legacy master-file cleanup migration is missing.");
            string masterCleanupSql = migrator.GenerateScript(migrations[cleanup - 1], migrations[cleanup]);
            Check(Regex.Matches(masterCleanupSql, "DROP COLUMN").Count == 12
                && masterCleanupSql.Contains("DROP COLUMN address1")
                && masterCleanupSql.Contains("DROP COLUMN msap_recid")
                && !masterCleanupSql.Contains("DROP TABLE"),
                "Cleanup migration must drop only the 12 retired columns (3 customer address lines + 9 msap_recid columns).");
            string rollbackSql = migrator.GenerateScript(migrations[cleanup], migrations[cleanup - 1]);
            Check(Regex.Matches(rollbackSql, "ADD ").Count == 12
                && rollbackSql.Contains("ADD address1") && rollbackSql.Contains("ADD msap_recid"),
                "Cleanup rollback must restore all 12 dropped columns.");
            Check(db.Model.FindEntityType(typeof(Tugboat))!.FindProperty("PortId") == null,
                "Tugboat must not retain PortId.");
            int removePort = Array.FindIndex(migrations, migration => migration.EndsWith("_RemoveTugboatPortId", StringComparison.Ordinal));
            Check(removePort > 0, "Tugboat PortId removal migration is missing.");
            var removePortSql = migrator.GenerateScript(migrations[removePort - 1], migrations[removePort]);
            Check(removePortSql.Contains("DROP COLUMN port_id") && !removePortSql.Contains("DROP TABLE"),
                "RemoveTugboatPortId migration must drop port_id cleanly.");
            Check(db.Model.FindEntityType(typeof(TugboatOwner))!.FindProperty("FixedRate") == null
                && new[] { "Agent", "Address2", "Address3", "Landline1", "Landline2", "Mobile1", "Mobile2" }
                    .All(property => db.Model.FindEntityType(typeof(Principal))!.FindProperty(property) == null),
                "Retired master-file fields remain mapped.");

            string folder = Path.Combine("REFERENCES", "MSAP - LEGACY DATA");
            if (Directory.Exists(folder))
            {
                await CheckPrincipalAddressesAsync(folder);
                await CheckCustomerAndTugboatLegacyCsvsAsync(folder);
                int files = 0;
                int records = 0;
                int unknownFlags = 0;
                foreach (string path in Directory.EnumerateFiles(folder, "*.csv").Where(path => MasterFileImportCsv.Kind(path) != null))
                {
                    await using var stream = File.OpenRead(path);
                    var file = new FormFile(stream, 0, stream.Length, "Files", Path.GetFileName(path));
                    var parsed = await MasterFileImportCsv.ReadAsync(file, CancellationToken.None);
                    files++;
                    records += parsed.Count;
                    foreach (var item in parsed)
                    {
                        foreach (string flag in new[] { "VATABLE", "COMPANYOWN" }.Where(item.Fields.ContainsKey))
                        {
                            if (item.Text(flag).Length == 0)
                            {
                                unknownFlags++;
                            }
                        }
                    }
                }
                Console.WriteLine($"Source CSV inspection ({folder}): {files} master/rate files, {records} rows, {unknownFlags} blank VAT/ownership flags needing confirmation. No database used.");
            }
            foreach (string field in new[] { "CommissioneeId", "CommissionRate", "Commissionees", "Commissionee", "StationCode",
                "CreditLimit", "CreditLimitAsOfToday", "RetentionRate", "HasMultipleTerms", "RequiresPriceAdjustment" })
            {
                Check(typeof(Customer).GetProperty(field) == null, $"Unused IBS customer field remains in MSAP: {field}");
            }
            Console.WriteLine("PASS: master/rate staging allowlist, correction boundaries, workbook headers/codes, explicit flags, terms, EF metadata and obsolete customer-field removal. No import executed.");
        }

        private static async Task<List<MasterFileImportCsv.Row>> ReadAsync(string name, string contents)
        {
            await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(contents));
            return await MasterFileImportCsv.ReadAsync(new FormFile(stream, 0, stream.Length, "Files", name), CancellationToken.None);
        }

        private static async Task CheckPrincipalAddressesAsync(string folder)
        {
            string path = Path.Combine(folder, "principal.csv");
            var expected = new Dictionary<string, string>();
            using (var reader = new StreamReader(path))
            using (var csv = new CsvHelper.CsvReader(reader, CultureInfo.InvariantCulture))
            {
                await csv.ReadAsync();
                csv.ReadHeader();
                while (await csv.ReadAsync())
                {
                    var key = csv.GetField("AGENT")!.Trim().PadLeft(4, '0') + "/" + csv.GetField("NUMBER")!.Trim().PadLeft(4, '0');
                    expected[key] = string.Join(" ", new[] { "ADDRESS1", "ADDRESS2", "ADDRESS3" }
                        .Select(column => csv.GetField(column)?.Trim() ?? string.Empty)
                        .Where(value => value.Any(character => character != '-' && !char.IsWhiteSpace(character))));
                }
            }
            await using var input = File.OpenRead(path);
            var rows = await MasterFileImportCsv.ReadAsync(new FormFile(input, 0, input.Length, "Files", "principal.csv"), default);
            Check(rows.All(row => row.Text("ADDRESS") == expected[row.Code("AGENT", 4) + "/" + row.Code("NUMBER", 4)]), "Source Principal CSV lost address lines.");
            Check(rows.All(row => row.Text("TIN").Length == 0 || Regex.IsMatch(row.Text("TIN"), @"^\d{3}-\d{3}-\d{3}-\d{5}$")),
                "Principal CSV left uncleaned VFP TIN masks or unpadded TINs.");
            var document = new MasterFileImportDocument { Kind = "principal", FileName = "principal.csv",
                Rows = rows.Select(row => new MasterFileImportRow { Row = row.Number, Fields = row.Fields.ToDictionary(pair => pair.Key, pair => pair.Value) }).ToList() };
            await using var cleaned = new MemoryStream(await MasterFileImportWorkbook.WriteAsync([document], default));
            var returned = await MasterFileImportWorkbook.ReadAsync(new FormFile(cleaned, 0, cleaned.Length, "Files", "cleaned.xlsx"), default);
            Check(returned.Single().Rows.All(row => row.Text("ADDRESS") == expected[row.Code("AGENT", 4) + "/" + row.Code("NUMBER", 4)]),
                "Cleaned Principal workbook dropped or duplicated address lines.");
            await CheckBillingPrintAddressAsync(rows.First().Text("ADDRESS"));
            Console.WriteLine($"PASS: {expected.Count} Principal source addresses survive CSV and cleaned-workbook round-trip; billing print retains the complete address.");
        }

        private static async Task CheckCustomerAndTugboatLegacyCsvsAsync(string folder)
        {
            await using (var customerStream = File.OpenRead(Path.Combine(folder, "customer.csv")))
            {
                var customers = await MasterFileImportCsv.ReadAsync(new FormFile(customerStream, 0, customerStream.Length, "Files", "customer.csv"), default);
                Check(customers.Count == 94, $"Expected 94 legacy customers, found {customers.Count}.");
                Check(customers.All(row => !row.Fields.ContainsKey("ADDRESS1") && !row.Fields.ContainsKey("ADDRESS2") && !row.Fields.ContainsKey("ADDRESS3")),
                    "Customer CSV retained legacy ADDRESS1-3 fields.");
                Check(customers.All(row => row.Text("TIN").Length == 0 || Regex.IsMatch(row.Text("TIN"), @"^\d{3}-\d{3}-\d{3}-\d{5}$")),
                    "Customer CSV left uncleaned VFP TIN masks or unpadded TINs.");
            }
            await using (var tugboatStream = File.OpenRead(Path.Combine(folder, "tugboat.csv")))
            {
                var tugboats = await MasterFileImportCsv.ReadAsync(new FormFile(tugboatStream, 0, tugboatStream.Length, "Files", "tugboat.csv"), default);
                var ownedCount = tugboats.Count(row => row.Text("OWNER").Length == 0);
                var externalCount = tugboats.Count(row => row.Text("OWNER").Length > 0);
                Check(tugboats.Count == 159 && ownedCount == 12 && externalCount == 147
                    && tugboats.All(row => !row.Fields.ContainsKey("COMPANYOWN")),
                    $"Expected 12 owned and 147 external tugboats without conflicts, found {ownedCount} owned / {externalCount} external.");
                var document = new MasterFileImportDocument { Kind = "tugboat", FileName = "tugboat.csv",
                    Rows = tugboats.Select(row => new MasterFileImportRow { Row = row.Number, Fields = row.Fields.ToDictionary(pair => pair.Key, pair => pair.Value) }).ToList() };
                await using var cleaned = new MemoryStream(await MasterFileImportWorkbook.WriteAsync([document], default));
                var returned = await MasterFileImportWorkbook.ReadAsync(new FormFile(cleaned, 0, cleaned.Length, "Files", "tugboat-cleaned.xlsx"), default);
                Check(returned.Single().Rows.Count == 159 && returned.Single().Rows.Count(row => row.Text("OWNER").Length == 0) == 12,
                    "Cleaned Tugboat workbook lost ownership counts on round-trip.");
            }
            Console.WriteLine("PASS: 94 Customer TINs/addresses and 159 Tugboat records (12 owned, 147 external) verified against REFERENCES/MSAP - LEGACY DATA.");
        }

        private static async Task CheckBillingPrintAddressAsync(string address)
        {
            var billing = new Billing
            {
                MsapBillingId = 1, MsapBillingNumber = "ADDRESS-CHECK", Status = IBS.Utility.MSAP.Constants.MsapConstants.BillingStatus.ForCollection,
                Revision = 1, ApprovedRevision = 1, ApprovedByUserId = "check", ApprovedAt = DateTime.Now,
                Principal = new Principal { PrincipalName = "Principal", Address = address }, Terms = "COD",
                Customer = new Customer(), Vessel = new Vessel { VesselName = "Check vessel" }, Port = new Port { PortName = "Check port" }
            };
            var repository = DispatchProxy.Create<IBS.DataAccess.MSAP.Repository.Msap.IRepository.IBillingRepository, CollectionCheck.CheckProxy>();
            ((CollectionCheck.CheckProxy)(object)repository).Handler = (method, _) => method.Name switch
            {
                "GetAsync" => Task.FromResult<Billing?>(billing),
                "GetPaidDispatchTicketsAsync" => Task.FromResult<List<DispatchTicket>?>([]),
                "GetUniqueTugboatsListAsync" => Task.FromResult<List<string>?>([]),
                _ => throw new InvalidOperationException("Unexpected billing print operation: " + method.Name)
            };
            var work = DispatchProxy.Create<IBS.DataAccess.MSAP.Repository.IRepository.IUnitOfWork, CollectionCheck.CheckProxy>();
            ((CollectionCheck.CheckProxy)(object)work).Handler = (_, _) => repository;
            var controller = new IBSWeb.Areas.MSAP.Controllers.BillingController(work, null!, null!, null!,
                NullLogger<IBSWeb.Areas.MSAP.Controllers.BillingController>.Instance);
            var result = await controller.Print(1, default) as FileContentResult;
            Check(result != null, "Billing print did not produce a workbook.");
            using var print = new ExcelPackage(new MemoryStream(result!.FileContents));
            Check(print.Workbook.Worksheets[0].Cells["B3"].Text == address + " TERMS: COD", "Billing print lost part of the Principal address.");
        }

        private static void MustReject(Action action)
        {
            try
            {
                action();
            }
            catch (InvalidDataException)
            {
                return;
            }
            throw new InvalidOperationException("Missing source value was silently converted to a known value.");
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
