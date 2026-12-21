# MSAP Changelog

User-facing updates and improvements for the **MMSI Sales & Accounting Program (MSAP)**.

---

## [v0.1.7] - 2026-12-21

### Added
- **Customer VAT-Inclusive Default & Overridable Billing Tax Settings:** Added a **Rates VAT Inclusive** default on Customer master files (defaulting to on so existing customers remain unchanged) and allowed **VAT**, **VAT inclusive**, **Print withholding**, and **Print discount** to be overridden during **Billing Preparation** with live 12% VAT gross-up for VAT-exclusive billings, plain-text customer defaults, and matching override flags on **Billing Review**.

---

## [v0.1.6] - 2026-12-18

### Added
- **Printable Billing Adjustment Authorization Form:** Added a US Letter printable authorization form (Prepared By / Approved By) accessible from **Adjust billing** (pre-filled with live Before vs. Proposed rate, basis, discount, and net billing variance) and from finalized-period **Reopen for revision** on Billing Review so staff can print, sign, and upload the required authorization document directly.
- **Deferred Billing Authorization Upload & Final Approval Gate:** Billing adjustments can now be saved without uploading the signed authorization document right away so changes are never lost while waiting for a signatory; staff can reprint the saved authorization form and upload the signed copy directly from **Billing Review** (with a **Needs Auth File** badge and filter on the Billing list), while **Approve final bill** stays locked until the signed document is attached.
- **Printable Other Tug Charge Reopen Authorization Form:** Added a US Letter printable reopen authorization form (Prepared By / Approved By) beside **Reopen to revise** on all confirmed Other Tug Charges, showing allocated tickets, IBS Net Expense / Input VAT / AP liability to reverse, and audit tracking remarks.
- **Printable Finalized Dispatch Ticket Void Authorization Form:** Added a US Letter printable void authorization and variance impact sheet on finalized/adjusted Dispatch Tickets (accessible from **COS Details** and **Dispatch Ticket Preview**, even while still billed or collected) that highlights exact revenue, SBMA, and AP report variances, affected monthly reports, downstream Billing/Collection/AP/COS cascade impacts, and the mandatory unwind sequence before voiding.

### Changed
- **Authorization Review Bar & Printable Highlights:** Streamlined the pending-authorization bar on **Billing Review** into a compact single-row control (combining file selection into one button that swaps out **Print form** once a file is chosen) with a disabled **Approve final bill** button while awaiting upload, and highlighted notable changes, variances, and AP reversals with MSAP's amber palette across all three US Letter printable authorization forms.

### Removed
- **Fuel Factors & Weekly Fuel Price Update Workflow:** Removed `FuelFactorLiters` / fuel factor columns and the weekly fuel price adjustment workflow from Rate Updates, Rate Editor, Tariff/BAF imports, and the MSAP dashboard.

---

## [v0.1.5] - 2026-12-07

### Changed
- **Vessel Schedule Review Cleanup:** Removed deprecated schedule-level manual rate counters, review cards, and the unused **Adopt table rate** action from Schedule Details since rates are managed exclusively in the Rate Editor.

### Fixed
- **Vessel Schedule Revisions & Voided Tickets:** Voided Dispatch Tickets no longer block revising a schedule, and schedule revision history now displays the previous Customer, Vessel, Port, and Terminal names instead of raw IDs.
- **Vessel Schedule Board Search, Conflicts & Navigation:** Moved cross-date board search into SQL for faster lookups, fixed the calendar range modal so overlap warnings stay accurate when port/terminal/status filters are active, synced required tugboat counts on multi-tug bookings, and kept the **Tugboats** tab active when clicking Previous, Next, or **Today**.

---

## [v0.1.4] - 2026-12-05

### Changed
- **Billing Review (`Override Review`, `Approval Strip`, & Mobile Cards):** Redesigned the **Overridden values flagged for review & approval** card with a soft amber icon badge, change count pill, signed color-coded **Delta** column, strikethrough previous **Total Billing Amount**, and a revision/reason footer; added stacked mobile cards for both overrides and **Basic and BAF charges**, refined the 3-step approval banner and overridden totals cards, and aligned mobile header buttons side-by-side.
- **Record Collection & Collection Details (`Create` / `Edit` / `Preview`):** Updated **Record collection** with a 5/4/3 filter bar, bordered **Billing allocation** card with mobile selectable cards, 7/5 payment and settlement layout with a live match/mismatch status banner, and 50/50 mobile footer actions; refined **Receipt banking** on Collection Details so **Record deposit / redeposit**, **Record clearing**, **Return check**, **Void receipt**, and **Revert banking step** follow a clean, consistent MSAP button hierarchy.
- **Vessel Schedules Board (`1440p`, `1024p`, & Mobile Feed):** Slimmed desktop/laptop day columns so 5–6 days fit comfortably at once with a crisp **Today** highlight and centered empty-day states, and converted the mobile view from a sideways carousel into a vertical day schedule feed that keeps breadcrumbs, location, **Today**, and **Search & Filters** accessible while hiding empty days in multi-day ranges.

---

## [v0.1.3] - 2026-12-04

### Added
- **Guided Rate Upload & Add-Rates Wizards:** Added step-by-step modals with top timeline progress indicators for uploading Excel rate sheets (`Choose table → Prepare Excel → Upload & compare`) and adding multiple customer services in one pass (`Customer & location → Select services → Enter rates`).
- **Booking Focus Mode in Rate Editor:** Opening the Rate Editor from a vessel schedule now focuses directly on that booking's service rates with a clear return CTA and an optional toggle for full filters and exports.

### Changed
- **Rate Updates Hub (`RateUpload/Index`):** Simplified the header to two primary actions (`Upload rates (.xlsx)` and `Edit rates` defaulting to Combined Basic & BAF), moved `All updates` / `Awaiting review` filters into **Recent submissions**, and moved **Weekly fuel price adjustments** into a collapsible accordion at the bottom.
- **Rate Editor & Comparison Review (`Editor` & `Details`):** Eliminated sideways scrolling on laptop screens by merging identity columns and compacting inputs, turned the **Rate Progress** sidebar into a horizontal stepper below breadcrumbs on laptops/mobile, added instant search, `All / Changed / New` filters, **Select all**, and a sticky bottom approval bar.
- **Weekly Fuel Price Update (`FuelUpdate`):** Improved laptop and mobile button/control bar responsiveness and widened the inline New Rate input so 6-digit amounts are not clipped.

### Fixed
- **Excel Export (`FuelFactorLiters`):** Fixed active Tariff `.xlsx` exports formatting `FuelFactorLiters` as a date (`1900-09-06 00:00`) instead of a number (`0.##`).
- **Draft Rate Approval Permissions:** Allowed users with `ApproveRateUpload` permission to select rows and approve unsubmitted rate drafts prepared by other users while preserving the original preparer's name in audit records.

---

## [v0.1.2] - 2026-12-03

### Changed
- **Dashboard (`Next Actions` & Operations Quick Info):** Converted **Next Actions** into a toggleable slide-over drawer on laptops (`≤ 1180px`) and mobile so it no longer overlaps page content while keeping the sticky left sidebar on widescreens; locked **Operations · Today** stat cards to 4 across on desktop/laptops and a 2×2 grid on mobile.
- **Schedule Form (`Create` / `Edit`):** Compacted **Booking summary** and **Before you save** on laptops and mobile into a clean, borderless layout without stretching empty side panels.
- **Schedule Details (`Review` / `Details`):** Compacted the bottom summary, customer details, and post-approval notes on laptops and mobile, aligned all header, section, booking, and approval action buttons cleanly, and kept **Booking actions** at the bottom across both Operations and Approver views.
- **Billing Review (`Basic and BAF amounts`):** Replaced the cramped bordered cards with a borderless 2-column financial ledger (stacked on mobile) and adapted labels so bills without discounts show **Basic (Tariff)** / **BAF** with a quiet `No discount applied` note rather than *"after discount"*.

---

## [v0.1.1] - 2026-11-28

### Changed
- **Vessel Schedules & COS Lists:** Improved mobile layout with horizontally scrollable status filter pills, removed redundant filter/action clutter on `All List` and `COS records`, and added a clear (`×`) button to the date filter for touch devices.
- **Schedule Form (`Create` / `Edit`):** Combined **Tugboats & services** with **Available Tugs** into one unified panel with click-to-toggle company tugboat assignment, a full-width **Add tugboat** row, and no pre-filled empty tugboat card on load.

---

## [v0.1.0] - 2026-11-26

### Added
- **What's New popup:** View the latest MSAP updates automatically on the dashboard after a release, or reopen them anytime from the user menu.
- **Full-Screen Calendar Range Selector:** Pick single days or multi-month ranges (up to 1 year) across **1 Day**, **1M**, **3M**, **6M**, and **1Y** views with desktop drag, controlled **Start / End** selection, and color-coded status indicators without full-page reloads.
- **Operational Triage & Schedule Detail Modal:** Filter Vessel Schedules by **Conflicts**, **Needs Tugs**, **Pending Review**, or **Missing Tickets**, and click any schedule or tugboat assignment to open a screenshot-ready Schedule Detail modal.

### Changed
- **Vessel Schedules Day-Columns & Tugboat Matrix:** Replaced the permanent calendar sidebar with full-height horizontally scrollable day columns (up to 15 days) and a compact vertical list for longer ranges, added inline **Schedule Conflict** dividers between conflicting schedules, folded search and filters out of the way, and upgraded the **Tugboats** view to a readable Tugboat × Day matrix on desktop/laptop and borderless stacked rows on mobile.
- **Schedule Form Polish:** Added quick duration pills (`+1h` to `+6h`), board filter pre-fill, and a live Free vs. Booked tugboat availability panel with one-click assignment.
