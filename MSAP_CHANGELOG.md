# MSAP Changelog

User-facing updates and improvements for the **MMSI Sales & Accounting Program (MSAP)**.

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
