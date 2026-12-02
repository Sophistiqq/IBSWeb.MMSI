using IBS.Models.MSAP.ViewModels;

namespace IBS.Services.MSAP
{
    public static class MasterFileImportColumns
    {
        public static string[] Kinds => ["bankacct", "customer", "port", "services", "tugboatowner", "tugmaster", "vessel", "terminal", "tugboat", "principal", "tariff"];

        public static List<MasterFileImportColumn> For(string kind)
        {
            string[] columns = kind switch
            {
                "bankacct" => ["CODE|Bank account code", "BANK|Bank", "BANKNAME|Branch", "ACCOUNTNO|Account number", "ACCOUNTNAM|Account name"],
                "tariff" => ["DATE|Effective date", "CUSTNO|Customer code", "PORT|Port code", "TERMINAL|Port-terminal code", "SERVICE|Service code", "DISPATCH|Tariff amount", "BAF|Final BAF amount", "TYPE|Vessel type", "TARIFFFUELFACTOR|Tariff fuel factor (L)", "BAFFUELFACTOR|BAF fuel factor (L)"],
                "customer" => ["NUMBER|Customer code", "NAME|Customer name", "ADDRESS|Address", "ZIP|ZIP code", "TIN|TIN", "BUSINESS|Business style", "TERMS|Payment term days", "VATTYPE|VAT type", "WHT|Withholding tax (2307)", "WVAT|Withholding VAT (2306)", "COSDISCOUNT|Default COS discount (%)", "ACTIVE|Active"],
                "principal" => ["AGENT|Customer code", "NUMBER|Principal code", "NAME|Principal name", "ADDRESS|Address", "TIN|TIN", "BUSINESS|Business style", "TERMS|Payment term days", "VATABLE|VAT registered", "ACTIVE|Active"],
                "tugmaster" => ["EMPNO|Captain code", "NAME|Captain name", "ACTIVE|Active"],
                "services" => ["NUMBER|Service code", "DESC|Service name"],
                "vessel" => ["NUMBER|Vessel code", "NAME|Vessel name", "TYPE|Vessel type"],
                "terminal" => ["NUMBER|Port-terminal code", "NAME|Terminal name", "IOC|IOC terminal"],
                "tugboat" => ["NUMBER|Tugboat code", "NAME|Tugboat name", "OWNER|Owner code"],
                "port" => ["NUMBER|Port code", "NAME|Port name"],
                "tugboatowner" => ["NUMBER|Owner code", "NAME|Owner name"],
                _ => throw new InvalidDataException("Unsupported master-file kind.")
            };
            return columns.Select(value =>
            {
                string[] parts = value.Split('|');
                return new MasterFileImportColumn
                {
                    Key = parts[0], Label = parts[1], Choices = parts[0] is "ACTIVE" or "VATABLE" or "COMPANYOWN" or "WHT" or "WVAT" or "IOC" ? ["True", "False"]
                        : parts[0] == "VATTYPE" ? ["Vatable", "Exempt", "Zero-Rated"] : kind is "vessel" or "tariff" && parts[0] == "TYPE" ? ["L", "F"] : [],
                    Required = parts[0] is "NUMBER" or "NAME" or "CODE" or "DESC" or "EMPNO" or "ACTIVE" or "COMPANYOWN" or "TERMS" or "AGENT"
                        or "WHT" or "WVAT" or "COSDISCOUNT" or "IOC" or "CUSTNO" or "TERMINAL" or "SERVICE" or "DATE" or "DISPATCH" or "BAF"
                        or "BANK" or "ACCOUNTNO" or "ACCOUNTNAM" || kind == "customer" && parts[0] is "TIN" or "ZIP" || kind == "vessel" && parts[0] == "TYPE"
                        || kind == "tariff" && parts[0] == "PORT",
                    Note = Guidance(kind, parts[0])
                };
            }).ToList();
        }

        public static List<MasterFileImportColumn> ForInput(string kind)
        {
            var columns = For(kind);
            columns.Add(new MasterFileImportColumn { Key = "RECID", Label = "Legacy source ID (optional)" });
            if (kind is "customer" or "principal")
            {
                columns.AddRange(
                [
                    new MasterFileImportColumn { Key = "ADDRESS1", Label = "Address line 1" },
                    new MasterFileImportColumn { Key = "ADDRESS2", Label = "Address line 2" },
                    new MasterFileImportColumn { Key = "ADDRESS3", Label = "Address line 3" }
                ]);
            }
            if (kind == "customer")
            {
                columns.Add(new MasterFileImportColumn { Key = "VATABLE", Label = "Legacy VAT registered" });
            }
            if (kind == "tugboat")
            {
                columns.AddRange(
                [
                    new MasterFileImportColumn { Key = "COMPANYOWN", Label = "Company owned" },
                    new MasterFileImportColumn { Key = "PORT", Label = "Home port code" }
                ]);
            }
            if (kind == "tariff")
            {
                columns.Add(new MasterFileImportColumn { Key = "VESSEL", Label = "Legacy vessel code" });
            }
            return columns;
        }

        private static string Guidance(string kind, string key)
        {
            return key switch
            {
                "WHT" => "Confirm True or False for withholding tax (2307).\nDo not infer this from VAT registration.\nDo not assume all customers withhold.",
                "WVAT" => "Confirm True or False for withholding VAT (2306), independently of withholding tax and VAT type.",
                "VATTYPE" => "Confirm Vatable, Exempt or Zero-Rated per customer.\nLegacy VATABLE=False does not distinguish Exempt from Zero-Rated.",
                "VATABLE" when kind == "customer" => "Legacy indicator only.\nComplete VAT type for the confirmed classification; withholding is supplied separately.",
                "VATABLE" or "ACTIVE" or "COMPANYOWN" or "IOC" => "Confirm True or False.\nBlank means unknown, not False.",
                "COSDISCOUNT" => "Confirm the default COS discount from 0 to 100 percent.\nEnter 0 explicitly for no discount.",
                "ZIP" => "Supply the real ZIP code.\nDo not enter invented zeros to fill a missing value.",
                "TIN" => "Confirm the registered TIN/branch as supplied by Accounting.\nPreserve leading zeros; do not invent a replacement TIN.\nExisting Customer-form format differences need review.",
                "ADDRESS" when kind == "principal" => "Supply the principal billing address in this field.",
                "ADDRESS" when kind == "customer" => "Supply the customer billing address in this field.",
                "ADDRESS1" or "ADDRESS2" or "ADDRESS3" => "Supply the billing address.\nAt least one address line is needed; leave unused extra lines blank.",
                "TERMS" => "Payment term days: 0 means COD.\nConfirm missing terms; the corresponding shared IBS payment term must exist.",
                "OWNER" => "Leave blank for company-owned tugboats.\nFor external tugboats, use the 3-digit owner master code, not a database ID.",
                "PORT" => "Supply the confirmed port master code.",
                "NUMBER" when kind == "terminal" => "Port-terminal code, for example 001-002.\nThe prefix must match an existing port code.",
                "AGENT" or "CUSTNO" => "Use the service customer master code, preserving leading zeros.",
                "DISPATCH" or "BAF" => "Supply a nonnegative amount with at most four decimal places.\nBlank is missing; 0 is explicit.\nImported amounts are staged for rate approval.",
                "TYPE" when kind == "tariff" => "Optional vessel type: L/LOCAL, F/FOREIGN, or blank for generic.",
                "TARIFFFUELFACTOR" => "Optional liters factor (0–100,000) if Dispatch rate auto-adjusts on Weekly Fuel Price updates. Leave blank for standard fixed Dispatch rates.",
                "BAFFUELFACTOR" => "Optional liters factor (0–100,000, e.g. 350, 310, 525) if BAF rate auto-adjusts on Weekly Fuel Price updates. Leave blank to exclude.",
                "DATE" => "Effective date in yyyy-MM-dd format.\nDo not replace historical dates merely to clear validation.",
                "RECID" => "Optional legacy source ID for traceability.\nNever substitute this for a business code or current database ID.",
                _ => "Confirm this master value.\nKeep business codes as text and preserve leading zeros."
            };
        }

        public static bool Missing(MasterFileImportColumn column, MasterFileImportCsv.Row row, string kind)
        {
            if (row.Text(column.Key).Length > 0)
            {
                return false;
            }
            return column.Required || column.Key == "VATTYPE" && row.Text("VATABLE").ToUpperInvariant() is not ("TRUE" or "T" or "1")
                || column.Key == "VATABLE" && kind == "principal"
                || column.Key == "ADDRESS" && kind is "principal" or "customer"
                || column.Key == "OWNER" && row.Text("COMPANYOWN").ToUpperInvariant() is "FALSE" or "F" or "0";
        }
    }
}
