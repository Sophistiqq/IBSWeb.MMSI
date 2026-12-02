(() => {
    'use strict';

    const root = document.getElementById('fuelReviewApp');
    if (!root) return;

    const state = JSON.parse(document.getElementById('fuelReviewData').textContent);
    const isEditable = root.dataset.editable === 'true';
    const isRevision = root.dataset.revision === 'true';
    const priorCumulative = Number(root.dataset.priorCumulative || '0');

    const dateInput = document.getElementById('fuelReviewDate');
    const deltaInput = document.getElementById('fuelReviewDelta');
    const remarksInput = document.getElementById('fuelReviewRemarks');
    const recalcBtn = document.getElementById('fuelRecalcBtn');
    const saveDraftBtn = document.getElementById('fuelSaveDraftBtn');
    const approveBtn = document.getElementById('fuelApproveBtn');
    const searchInput = document.getElementById('fuelSearchInput');
    const selectAllCb = document.getElementById('fuelSelectAll');
    const tbody = document.getElementById('fuelReviewBody');
    const cumChip = document.getElementById('fuelCumulativeChip');
    const selectedChip = document.getElementById('fuelSelectedChip');
    const breakdownChip = document.getElementById('fuelBreakdownChip');
    const filterCountEl = document.getElementById('fuelFilterCount');
    const footerSummaryEl = document.getElementById('fuelFooterSummary');
    const kindButtons = Array.from(document.querySelectorAll('[data-fuel-kind]'));

    let kindFilter = 'all';
    let busy = false;
    let dirty = false;

    const getToken = () => root.querySelector('[name="__RequestVerificationToken"]').value;
    const fmtNum = v => Number(v ?? 0).toLocaleString('en-PH', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
    const fmtSigned = v => {
        const n = Number(v ?? 0);
        return `${n > 0 ? '+' : ''}${fmtNum(n)}`;
    };
    const kindLabel = k => (k === 2 || String(k).toUpperCase() === 'BAF') ? 'BAF' : 'Tariff';
    const vesselLabel = vt => vt === 'LOCAL' ? 'Local' : vt === 'FOREIGN' ? 'Foreign' : '';

    const isVisible = row => {
        const k = kindLabel(row.rateKind);
        if (kindFilter !== 'all' && k !== kindFilter) return false;
        const q = (searchInput?.value || '').trim().toLowerCase();
        if (!q) return true;
        return `${row.customerCode} ${row.customerName} ${row.portName} ${row.terminalName} ${row.serviceName} ${k} ${vesselLabel(row.vesselType)}`
            .toLowerCase().includes(q);
    };

    const updateSummary = () => {
        const delta = Number(deltaInput.value || '0');
        if (Number.isFinite(delta) && cumChip) {
            cumChip.textContent = `₱${fmtNum(priorCumulative + delta)}/L`;
        }
        const total = state.rows.length;
        const selected = state.rows.filter(r => r.selected).length;
        const edited = state.rows.filter(r => r.isManuallyEdited).length;
        const bafCount = state.rows.filter(r => kindLabel(r.rateKind) === 'BAF').length;
        const tariffCount = total - bafCount;
        if (selectedChip) selectedChip.textContent = `${selected} / ${total}`;
        if (breakdownChip) breakdownChip.textContent = `${bafCount} / ${tariffCount}`;
        if (footerSummaryEl) {
            footerSummaryEl.textContent = total === 0
                ? '0 opted-in rates (approving will log this weekly fuel price entry)'
                : `${selected} of ${total} rate(s) selected${edited > 0 ? ` · ${edited} manually adjusted` : ''}`;
        }
        if (selectAllCb) {
            const visible = state.rows.filter(isVisible);
            const visSelected = visible.filter(r => r.selected).length;
            selectAllCb.checked = visible.length > 0 && visSelected === visible.length;
            selectAllCb.indeterminate = visSelected > 0 && visSelected < visible.length;
        }
    };

    const renderRows = () => {
        tbody.replaceChildren();
        const visible = state.rows.filter(isVisible);
        if (filterCountEl) {
            filterCountEl.textContent = `Showing ${visible.length} of ${state.rows.length}`;
        }

        if (visible.length === 0) {
            const tr = document.createElement('tr');
            const td = document.createElement('td');
            td.colSpan = 7;
            td.className = 'ui-caption ui-muted text-center';
            td.style.padding = '1.25rem';
            td.textContent = state.rows.length === 0
                ? 'No tariffs currently have a Fuel Factor (L) configured. Set Fuel (L) in Rate Editor to opt rates in, or approve now to record this week\'s fuel change.'
                : 'No rows match the current filter.';
            tr.append(td);
            tbody.append(tr);
            updateSummary();
            return;
        }

        const frag = document.createDocumentFragment();
        visible.forEach(row => {
            const tr = document.createElement('tr');
            if (!row.selected) tr.classList.add('fuel-row-excluded');
            if (row.isManuallyEdited) tr.classList.add('fuel-row-edited');

            // Checkbox
            const tdSel = document.createElement('td');
            tdSel.className = 'text-center';
            if (isEditable) {
                const cb = document.createElement('input');
                cb.type = 'checkbox';
                cb.checked = !!row.selected;
                cb.setAttribute('aria-label', `Include ${row.customerName} ${row.serviceName}`);
                cb.addEventListener('change', () => {
                    row.selected = cb.checked;
                    tr.classList.toggle('fuel-row-excluded', !row.selected);
                    dirty = true;
                    updateSummary();
                });
                tdSel.append(cb);
            } else {
                tdSel.textContent = row.selected ? '✓' : '—';
            }
            tr.append(tdSel);

            // Type badge
            const tdKind = document.createElement('td');
            const k = kindLabel(row.rateKind);
            const badge = document.createElement('span');
            badge.className = `modern-badge-sm ${k === 'BAF' ? 'status-open' : 'status-pending'}`;
            badge.textContent = k;
            tdKind.append(badge);
            tr.append(tdKind);

            // Customer / Terminal / Service (compact 2-line max)
            const tdDesc = document.createElement('td');
            const strong = document.createElement('strong');
            strong.textContent = row.customerName;
            const sub = document.createElement('small');
            sub.className = 'fuel-row-sub';
            const vt = vesselLabel(row.vesselType);
            sub.textContent = `${row.portName} / ${row.terminalName} · ${row.serviceName}${vt ? ` (${vt})` : ''}`;
            tdDesc.append(strong, sub);
            tr.append(tdDesc);

            // Baseline
            const tdBase = document.createElement('td');
            tdBase.className = 'text-end fuel-num';
            tdBase.textContent = fmtNum(row.baselineAmount);
            if (row.baselineDate) {
                const bDate = document.createElement('small');
                bDate.className = 'fuel-row-sub';
                bDate.textContent = row.baselineDate;
                tdBase.append(bDate);
            }
            tr.append(tdBase);

            // Factor
            const tdFactor = document.createElement('td');
            tdFactor.className = 'text-end fuel-num';
            tdFactor.textContent = `${fmtNum(row.fuelFactorLiters)}`;
            tr.append(tdFactor);

            // Delta
            const tdDelta = document.createElement('td');
            tdDelta.className = `text-end fuel-num ${row.deltaAmount < 0 ? 'fuel-delta-neg' : row.deltaAmount > 0 ? 'fuel-delta-pos' : ''}`;
            tdDelta.textContent = fmtSigned(row.deltaAmount);
            tr.append(tdDelta);

            // Proposed Rate (inline editable when editable)
            const tdNew = document.createElement('td');
            tdNew.className = 'text-end fuel-num';
            if (isEditable) {
                const inp = document.createElement('input');
                inp.type = 'number';
                inp.step = '0.01';
                inp.min = '0';
                inp.className = 'modern-input fuel-rate-input';
                inp.value = Number(row.proposedAmount ?? 0).toFixed(2);
                inp.setAttribute('aria-label', `New rate for ${row.customerName} ${row.serviceName}`);
                inp.addEventListener('input', () => {
                    const val = Number(inp.value);
                    if (Number.isFinite(val) && val >= 0) {
                        row.proposedAmount = Math.round(val * 100) / 100;
                        const autoVal = Math.max(0, Math.round((Number(row.baselineAmount) + Number(row.deltaAmount)) * 100) / 100);
                        row.isManuallyEdited = Math.abs(row.proposedAmount - autoVal) > 0.001;
                        tr.classList.toggle('fuel-row-edited', row.isManuallyEdited);
                        dirty = true;
                        updateSummary();
                    }
                });
                tdNew.append(inp);
            } else {
                const strongAmt = document.createElement('strong');
                strongAmt.textContent = fmtNum(row.proposedAmount);
                tdNew.append(strongAmt);
                if (row.isManuallyEdited) {
                    const tag = document.createElement('small');
                    tag.className = 'fuel-row-sub';
                    tag.textContent = 'Adjusted';
                    tdNew.append(tag);
                }
            }
            tr.append(tdNew);

            frag.append(tr);
        });

        tbody.append(frag);
        updateSummary();
    };

    const buildPayload = () => ({
        id: root.dataset.id,
        effectiveDate: dateInput.value.trim(),
        priceChangePerLiter: Number(deltaInput.value.trim() || '0'),
        remarks: remarksInput.value.trim() || null,
        isRevision,
        rows: state.rows.map(r => ({
            rowNumber: r.rowNumber,
            selected: !!r.selected,
            proposedAmount: Number(r.proposedAmount ?? 0)
        }))
    });

    const validateHeader = () => {
        if (!dateInput.value.trim()) {
            ModernAlert.warning('Select a valid effective date.');
            dateInput.focus();
            return false;
        }
        const raw = deltaInput.value.trim();
        if (raw === '' || Number.isNaN(Number(raw))) {
            ModernAlert.warning('Enter a valid fuel price change per liter (0.00 is allowed).');
            deltaInput.focus();
            return false;
        }
        return true;
    };

    recalcBtn?.addEventListener('click', async () => {
        if (busy || !validateHeader()) return;
        busy = true;
        recalcBtn.disabled = true;
        ModernAlert.showLoading('Recalculating rates from baseline…');
        try {
            const resp = await fetch(root.dataset.recalcUrl, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', RequestVerificationToken: getToken() },
                body: JSON.stringify(buildPayload())
            });
            if (resp.redirected) throw new Error('Your session may have expired. Sign in again.');
            const data = await resp.json();
            if (!resp.ok || !data.success) throw new Error(data.message || 'Could not recalculate rates.');

            state.rows = data.rows || [];
            state.effectiveDate = data.effectiveDate;
            state.priceChangePerLiter = data.priceChangePerLiter;
            state.cumulativePerLiter = data.cumulativePerLiter;
            dirty = true;
            ModernAlert.close();
            renderRows();
            ModernAlert.info(`Recalculated ${state.rows.length} rate(s) for ${fmtSigned(data.priceChangePerLiter)}/L.`);
        } catch (err) {
            ModernAlert.close();
            ModernAlert.error(err.message || 'Recalculation failed.');
        } finally {
            busy = false;
            recalcBtn.disabled = false;
        }
    });

    saveDraftBtn?.addEventListener('click', async () => {
        if (busy || !validateHeader()) return;
        busy = true;
        saveDraftBtn.disabled = true;
        ModernAlert.showLoading('Saving draft…');
        try {
            const resp = await fetch(root.dataset.saveUrl, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', RequestVerificationToken: getToken() },
                body: JSON.stringify(buildPayload())
            });
            if (resp.redirected) throw new Error('Your session may have expired. Sign in again.');
            const data = await resp.json();
            if (!resp.ok || !data.success) throw new Error(data.message || 'Could not save draft.');
            dirty = false;
            ModernAlert.close();
            ModernAlert.success('Draft saved.');
        } catch (err) {
            ModernAlert.close();
            ModernAlert.error(err.message || 'Save failed.');
        } finally {
            busy = false;
            saveDraftBtn.disabled = false;
        }
    });

    approveBtn?.addEventListener('click', async () => {
        if (busy || !validateHeader()) return;
        const selectedCount = state.rows.filter(r => r.selected).length;
        const delta = Number(deltaInput.value.trim() || '0');
        const effDate = dateInput.value.trim();

        const confirmation = await ModernAlert.confirm({
            title: isRevision ? 'Approve weekly fuel revision?' : 'Approve & activate weekly fuel rates?',
            text: `Effective ${effDate} (${fmtSigned(delta)}/L) · ${selectedCount} rate(s) will be ${isRevision ? 'updated in-place' : 'activated'} and eligible unbilled tickets recalculated.`,
            confirmText: isRevision ? 'Approve Revision' : 'Approve & Activate',
            cancelText: 'Keep Reviewing',
            icon: isRevision ? 'warning' : 'question'
        });
        if (!confirmation.isConfirmed) return;

        busy = true;
        approveBtn.disabled = true;
        ModernAlert.showLoading(isRevision ? 'Applying revision…' : 'Activating rates…');
        try {
            const resp = await fetch(root.dataset.approveUrl, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', RequestVerificationToken: getToken() },
                body: JSON.stringify(buildPayload())
            });
            if (resp.redirected) throw new Error('Your session may have expired. Sign in again.');
            const data = await resp.json();
            if (!resp.ok || !data.success) throw new Error(data.message || 'Approval failed.');
            dirty = false;
            window.location.assign(data.url || root.dataset.viewUrl);
        } catch (err) {
            ModernAlert.close();
            ModernAlert.error(err.message || 'Approval failed.');
        } finally {
            busy = false;
            approveBtn.disabled = false;
        }
    });

    deltaInput?.addEventListener('input', updateSummary);
    searchInput?.addEventListener('input', renderRows);
    kindButtons.forEach(btn => btn.addEventListener('click', () => {
        kindFilter = btn.dataset.fuelKind || 'all';
        kindButtons.forEach(b => b.classList.toggle('active', b === btn));
        renderRows();
    }));

    selectAllCb?.addEventListener('change', () => {
        const checked = selectAllCb.checked;
        state.rows.filter(isVisible).forEach(r => { r.selected = checked; });
        dirty = true;
        renderRows();
    });

    window.addEventListener('beforeunload', event => {
        if (dirty && isEditable) {
            event.preventDefault();
            event.returnValue = '';
        }
    });

    renderRows();
})();
