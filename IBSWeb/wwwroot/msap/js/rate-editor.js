(() => {
    'use strict';
    const editor = document.getElementById('rateEditor');
    if (!editor) return;

    const canEdit = editor.dataset.canEdit === 'true';
    const isCombined = editor.dataset.mode === 'combined';
    const model = JSON.parse(document.getElementById('rateEditorData').textContent);
    const body = document.getElementById('rateEditorRows');
    const error = document.getElementById('rateEditorError');
    const saveBtn = document.getElementById('rateSave');
    const submitBtn = document.getElementById('rateSubmit');
    const approveBtn = document.getElementById('rateApprove');
    const filters = ['Customer', 'Port', 'Terminal', 'Service'].map(name => document.getElementById('rate' + name));
    const vesselTypeFilter = document.getElementById('rateVesselType');
    const search = document.getElementById('rateSearch');
    const changedOnly = document.getElementById('rateChangedOnly');
    const pendingOnly = document.getElementById('ratePendingOnly');
    const paginationEl = document.getElementById('ratePagination');
    const prevPageBtn = document.getElementById('ratePrevPage');
    const nextPageBtn = document.getElementById('rateNextPage');
    const pageLabelEl = document.getElementById('ratePageLabel');

    const PAGE_SIZE = 100;
    let currentPage = 1;
    let dirty = false;
    let saving = false;

    const escape = value => $('<div>').text(value ?? '').html();
    const showError = message => {
        error.textContent = message || '';
        error.hidden = !message;
    };

    const normalizeAmount = raw => {
        const trimmed = (raw || '').trim();
        if (!trimmed) return '';
        return /^\d{1,3}(,\d{3})+(\.\d{1,4})?$/.test(trimmed) ? trimmed.replaceAll(',', '') : trimmed;
    };

    const scaled = value => {
        const normalized = normalizeAmount(value);
        if (!/^\d{1,14}(?:\.\d{1,4})?$/.test(normalized)) return null;
        const [whole, fraction = ''] = normalized.split('.');
        return BigInt(whole) * 10000n + BigInt(fraction.padEnd(4, '0'));
    };

    const validDate = value => /^\d{4}-\d{2}-\d{2}$/.test(value)
        && value >= '1900-01-01'
        && value <= '9998-12-31'
        && !Number.isNaN(Date.parse(value))
        && new Date(value + 'T00:00:00Z').toISOString().slice(0, 10) === value;

    const isTuesday = value => validDate(value) && new Date(value + 'T00:00:00Z').getUTCDay() === 2;

    const bafCycleStart = isoDate => {
        if (!validDate(isoDate)) return isoDate;
        const d = new Date(isoDate + 'T00:00:00Z');
        const daysSinceTuesday = (d.getUTCDay() - 2 + 7) % 7;
        d.setUTCDate(d.getUTCDate() - daysSinceTuesday);
        return d.toISOString().slice(0, 10);
    };

    const formatMoney = value => value == null
        ? 'No previous rate'
        : '₱' + Number(value).toLocaleString('en-PH', { minimumFractionDigits: 2, maximumFractionDigits: 4 });

    const normalizeFuelFactor = raw => {
        const trimmed = (raw ?? '').toString().trim();
        if (!trimmed) return '';
        return trimmed;
    };

    const parseFuelFactor = raw => {
        const norm = normalizeFuelFactor(raw);
        if (norm === '') return { valid: true, value: null };
        if (!/^\d{1,6}(?:\.\d{1,2})?$/.test(norm)) return { valid: false, value: null };
        const num = Number(norm);
        if (num < 0 || num > 100000) return { valid: false, value: null };
        return { valid: true, value: num > 0 ? norm : null };
    };

    // Normalize single vs combined rows into uniform state objects.
    const rows = isCombined
        ? (model.combinedRows || []).map(row => ({
            ...row,
            tariffAmount: row.tariffAmountText ?? '',
            tariffFuelFactor: row.tariffFuelFactorLiters != null ? String(row.tariffFuelFactorLiters) : '',
            bafAmount: row.bafAmountText ?? '',
            bafFuelFactor: row.bafFuelFactorLiters != null ? String(row.bafFuelFactorLiters) : '',
            originalTariffAmount: row.tariffAmountText ?? '',
            originalTariffDate: row.tariffEffectiveDate,
            originalBafAmount: row.bafAmountText ?? '',
            originalBafDate: row.bafEffectiveDate
        }))
        : (model.rows || []).map(row => ({
            ...row,
            amount: row.amountText ?? '',
            fuelFactor: row.fuelFactorLiters != null ? String(row.fuelFactorLiters) : '',
            originalAmount: row.amountText ?? '',
            originalDate: row.effectiveDate
        }));

    // Change detection helpers
    const fuelChanged = (currentRaw, storedVal) => {
        const parsed = parseFuelFactor(currentRaw);
        const curNum = parsed.valid && parsed.value != null ? Number(parsed.value) : null;
        const prevNum = storedVal != null && Number(storedVal) > 0 ? Number(storedVal) : null;
        return curNum !== prevNum;
    };

    const singleChanged = row => !row.existingRateId
        || row.effectiveDate !== row.baselineDate
        || scaled(row.amount) !== scaled(row.storedAmountText ?? '')
        || fuelChanged(row.fuelFactor, row.storedFuelFactorLiters);

    const singleIsNewDate = row => !row.baselineRateId || row.effectiveDate !== row.baselineDate;

    const combinedTariffChanged = row => {
        const amt = normalizeAmount(row.tariffAmount);
        if (amt === '') return false;
        return !row.tariffExistingRateId
            || row.tariffEffectiveDate !== row.tariffBaselineDate
            || scaled(amt) !== scaled(row.tariffStoredAmountText ?? '')
            || fuelChanged(row.tariffFuelFactor, row.tariffStoredFuelFactorLiters);
    };

    const combinedBafChanged = row => {
        const amt = normalizeAmount(row.bafAmount);
        if (amt === '') return false;
        return !row.bafExistingRateId
            || row.bafEffectiveDate !== row.bafBaselineDate
            || scaled(amt) !== scaled(row.bafStoredAmountText ?? '')
            || fuelChanged(row.bafFuelFactor, row.bafStoredFuelFactorLiters);
    };

    const rowChanged = row => isCombined
        ? (combinedTariffChanged(row) || combinedBafChanged(row))
        : singleChanged(row);

    const formatVesselType = value => value === 'LOCAL' ? 'Local' : value === 'FOREIGN' ? 'Foreign' : 'Generic';

    const rowVisible = row => {
        if (!filters.every((filter, index) => !filter.value || row[['customerId', 'portId', 'terminalId', 'serviceId'][index]] === Number(filter.value))) {
            return false;
        }
        if (vesselTypeFilter && vesselTypeFilter.value) {
            if (vesselTypeFilter.value === 'GENERIC') {
                if (row.vesselType) return false;
            } else if (row.vesselType !== vesselTypeFilter.value) {
                return false;
            }
        }
        if (changedOnly.checked && !rowChanged(row)) {
            return false;
        }
        if (isCombined && pendingOnly?.checked && !row.isPendingTariff && !row.isPendingBaf && !rowChanged(row)) {
            return false;
        }
        const query = search.value.trim().toLowerCase();
        if (!query) return true;
        return `${row.customerCode} ${row.customerName} ${row.portName} ${row.terminalName} ${row.serviceName} ${formatVesselType(row.vesselType)}`.toLowerCase().includes(query);
    };

    function addCell(tr, text) {
        const cell = document.createElement('td');
        cell.textContent = text;
        tr.append(cell);
        return cell;
    }

    function createSingleRowElement(row, pageRows) {
        const tr = document.createElement('tr');

        // Col 1: Customer & location
        const custCell = addCell(tr, '');
        const custTitle = document.createElement('strong');
        custTitle.className = 'rate-cell-primary';
        custTitle.textContent = `${row.customerCode} · ${row.customerName}`;
        const locSub = document.createElement('small');
        locSub.className = 'rate-cell-sub ui-caption ui-muted';
        locSub.textContent = `${row.portName} / ${row.terminalName}`;
        custCell.append(custTitle, locSub);

        // Col 2: Service & vessel type
        const svcCell = addCell(tr, '');
        const svcTitle = document.createElement('strong');
        svcTitle.className = 'rate-cell-primary';
        svcTitle.textContent = row.serviceName;
        svcCell.append(svcTitle);
        if (model.kind === 1) {
            const vBadge = document.createElement('span');
            vBadge.className = 'rate-vessel-tag';
            vBadge.textContent = formatVesselType(row.vesselType);
            svcCell.append(vBadge);
        }
        if (row.splitAcrossScheduleTickets || row.waiveMinimumHours) {
            const tip = document.createElement('small');
            tip.className = 'rate-cell-sub ui-caption ui-muted';
            tip.textContent = row.splitAcrossScheduleTickets
                ? 'Heads-up: per-call package split'
                : 'Heads-up: exact BAF hrs (no 1-hr min)';
            svcCell.append(tip);
        }

        // Col 3 & 4: Effective date + Amount (with previous rate caption under amount)
        ['effectiveDate', 'amount'].forEach((key, column) => {
            const input = document.createElement('input');
            input.type = column === 0 ? 'date' : 'text';
            input.className = 'modern-input';
            input.dataset.column = column;
            input.value = row[key];
            input.setAttribute('aria-label', `${row.customerName}, ${row.serviceName}: ${column === 0 ? 'effective date' : model.kind === 2 ? 'BAF amount' : 'tariff amount'}`);
            input.required = canEdit;
            input.readOnly = !canEdit;
            if (column === 0) {
                input.min = '1900-01-01';
                input.max = '9998-12-31';
                row.dateInput = input;
            } else {
                input.inputMode = 'decimal';
                input.autocomplete = 'off';
                input.placeholder = '0.00';
                row.amountInput = input;
            }

            input.addEventListener('input', () => {
                if (!canEdit) return;
                row[key] = input.value.trim();
                dirty = true;
                syncSingleRowClasses(row, tr);
                updateCountsOnly();
            });

            input.addEventListener('keydown', event => {
                if (event.key !== 'Enter') return;
                event.preventDefault();
                const idx = pageRows.indexOf(row);
                const next = pageRows[idx + (event.shiftKey ? -1 : 1)];
                next?.[column === 0 ? 'dateInput' : 'amountInput']?.focus();
            });

            input.addEventListener('paste', event => {
                if (!canEdit) { event.preventDefault(); return; }
                const text = event.clipboardData.getData('text').trim();
                if (!/[\t\r\n]/.test(text)) return;
                event.preventDefault();
                const cells = text.split(/\r?\n/).map(line => line.split('\t'));
                const start = pageRows.indexOf(row);
                const changes = [];
                for (let index = 0; index < cells.length; index++) {
                    if (!pageRows[start + index] || cells[index].length + column > 2) {
                        showError('Paste only into visible date and amount cells on this page. Add new rates before pasting.');
                        return;
                    }
                    for (let offset = 0; offset < cells[index].length; offset++) {
                        const target = column + offset;
                        let value = cells[index][offset].trim();
                        if (target === 1 && /^\d{1,3}(,\d{3})+(\.\d{1,4})?$/.test(value)) value = value.replaceAll(',', '');
                        if (target === 0 ? !validDate(value) : scaled(value) === null) {
                            showError(`Paste row ${index + 1}: use ISO dates (yyyy-mm-dd) and nonnegative amounts with at most four decimals.`);
                            return;
                        }
                        changes.push([pageRows[start + index], target, value]);
                    }
                }
                changes.forEach(([item, target, value]) => {
                    item[target === 0 ? 'effectiveDate' : 'amount'] = value;
                    const targetInput = item[target === 0 ? 'dateInput' : 'amountInput'];
                    if (targetInput) targetInput.value = value;
                    if (item.element) syncSingleRowClasses(item, item.element);
                });
                dirty = true;
                showError('');
                updateCountsOnly();
            });

            const cell = addCell(tr, '');
            cell.append(input);
            if (column === 1) {
                const prevMeta = document.createElement('small');
                prevMeta.className = 'rate-cell-sub ui-caption ui-muted';
                prevMeta.textContent = row.baselineDate
                    ? `Prev: ${row.baselineDate} · ₱${row.storedAmountText ?? ''}`
                    : 'No previous rate';
                cell.append(prevMeta);
            }
        });

        // Col 5: Fuel (L)
        const fuelInput = document.createElement('input');
        fuelInput.type = 'text';
        fuelInput.inputMode = 'decimal';
        fuelInput.autocomplete = 'off';
        fuelInput.className = 'modern-input rate-fuel-input';
        fuelInput.placeholder = 'Optional';
        fuelInput.value = row.fuelFactor ?? '';
        fuelInput.readOnly = !canEdit;
        fuelInput.setAttribute('aria-label', `${row.customerName}, ${row.serviceName}: fuel factor liters`);
        fuelInput.addEventListener('input', () => {
            if (!canEdit) return;
            row.fuelFactor = fuelInput.value.trim();
            dirty = true;
            syncSingleRowClasses(row, tr);
            updateCountsOnly();
        });
        row.fuelInput = fuelInput;
        addCell(tr, '').append(fuelInput);

        // Col 6: Status
        const action = addCell(tr, '');
        row.status = document.createElement('span');
        row.status.className = 'ui-caption';
        action.append(row.status);
        const discard = document.createElement('button');
        discard.type = 'button';
        discard.className = 'rate-discard';
        discard.textContent = 'Remove';
        discard.addEventListener('click', () => {
            rows.splice(rows.indexOf(row), 1);
            dirty = true;
            renderPage();
        });
        row.discard = discard;
        action.append(discard);

        row.element = tr;
        syncSingleRowClasses(row, tr);
        return tr;
    }

    function syncSingleRowClasses(row, tr) {
        const modified = singleChanged(row);
        const isNewDate = singleIsNewDate(row);
        tr.classList.toggle('rate-row-new', modified && isNewDate);
        tr.classList.toggle('rate-row-changed', modified && !isNewDate);
        row.dateInput.classList.toggle('rate-cell-new', isNewDate);
        row.amountInput.classList.toggle('rate-cell-changed', row.storedAmountText != null && scaled(row.amount) !== scaled(row.storedAmountText));
        row.amountInput.classList.toggle('rate-cell-new', row.storedAmountText == null);
        row.discard.hidden = !canEdit || (!modified && !model.id);
        const fuelValid = parseFuelFactor(row.fuelFactor).valid;
        const valid = validDate(row.effectiveDate) && scaled(row.amount) !== null && fuelValid;
        row.dateInput.setAttribute('aria-invalid', String(!validDate(row.effectiveDate)));
        row.amountInput.setAttribute('aria-invalid', String(scaled(row.amount) === null));
        if (row.fuelInput) {
            row.fuelInput.setAttribute('aria-invalid', String(!fuelValid));
            row.fuelInput.classList.toggle('rate-cell-changed', fuelChanged(row.fuelFactor, row.storedFuelFactorLiters));
        }
        row.status.textContent = !valid ? 'Check date / amount / fuel' : modified ? (isNewDate ? 'New dated rate' : 'Correction') : 'Unchanged';
    }

    function createCombinedRowElement(row) {
        const tr = document.createElement('tr');

        // Col 1: Customer & location
        const custCell = addCell(tr, '');
        const custTitle = document.createElement('strong');
        custTitle.className = 'rate-cell-primary';
        custTitle.textContent = `${row.customerCode} · ${row.customerName}`;
        const locSub = document.createElement('small');
        locSub.className = 'rate-cell-sub ui-caption ui-muted';
        locSub.textContent = `${row.portName} / ${row.terminalName}`;
        custCell.append(custTitle, locSub);

        // Col 2: Service & vessel type
        const serviceCell = addCell(tr, '');
        const svcStrong = document.createElement('strong');
        svcStrong.className = 'rate-cell-primary';
        svcStrong.textContent = row.serviceName;
        const vTag = document.createElement('span');
        vTag.className = 'rate-vessel-tag';
        vTag.textContent = formatVesselType(row.vesselType);
        serviceCell.append(svcStrong, vTag);
        if (row.contextNote) {
            const note = document.createElement('small');
            note.className = 'rate-cell-sub ui-caption ui-muted';
            note.textContent = row.contextNote;
            serviceCell.append(note);
        }

        // Col 3: Basic (Tariff) cell — compact 2-line layout (Amount + Fuel on top, Date + Prev below)
        const tariffCell = addCell(tr, '');
        const tariffTop = document.createElement('div');
        tariffTop.className = 'rate-combined-top';

        const tAmt = document.createElement('input');
        tAmt.type = 'text';
        tAmt.inputMode = 'decimal';
        tAmt.autocomplete = 'off';
        tAmt.className = 'modern-input';
        tAmt.placeholder = row.isPendingTariff ? 'Enter Basic ₱' : 'Basic ₱';
        tAmt.value = row.tariffAmount;
        tAmt.readOnly = !canEdit;
        tAmt.setAttribute('aria-label', `${row.customerName}, ${row.serviceName} Basic amount`);

        const tFuel = document.createElement('input');
        tFuel.type = 'text';
        tFuel.inputMode = 'decimal';
        tFuel.autocomplete = 'off';
        tFuel.className = 'modern-input';
        tFuel.placeholder = 'Fuel L';
        tFuel.title = 'Optional fuel factor (L) for all-in lumpsum dispatch escalation';
        tFuel.value = row.tariffFuelFactor ?? '';
        tFuel.readOnly = !canEdit;
        tFuel.setAttribute('aria-label', `${row.customerName}, ${row.serviceName} Basic fuel factor liters`);

        tariffTop.append(tAmt, tFuel);

        const tDate = document.createElement('input');
        tDate.type = 'date';
        tDate.className = 'modern-input rate-compact-date';
        tDate.min = '1900-01-01';
        tDate.max = '9998-12-31';
        tDate.value = row.tariffEffectiveDate;
        tDate.readOnly = !canEdit;
        tDate.setAttribute('aria-label', `${row.customerName}, ${row.serviceName} Basic effective date`);

        row.tDateInput = tDate;
        row.tAmtInput = tAmt;
        row.tFuelInput = tFuel;

        const tMeta = document.createElement('small');
        tMeta.className = 'rate-cell-sub ui-caption ui-muted';
        tMeta.textContent = row.tariffBaselineDate
            ? `Prev: ${row.tariffBaselineDate} · ₱${row.tariffStoredAmountText ?? ''}`
            : 'No previous Basic rate';
        tariffCell.append(tariffTop, tDate, tMeta);
        if (row.tariffSplitAcrossScheduleTickets) {
            const tTip = document.createElement('small');
            tTip.className = 'rate-cell-sub ui-caption ui-muted';
            tTip.textContent = 'Heads-up: per-call package split';
            tariffCell.append(tTip);
        }

        // Col 4: BAF cell — compact 2-line layout
        const bafCell = addCell(tr, '');
        const bafTop = document.createElement('div');
        bafTop.className = 'rate-combined-top';

        const bAmt = document.createElement('input');
        bAmt.type = 'text';
        bAmt.inputMode = 'decimal';
        bAmt.autocomplete = 'off';
        bAmt.className = 'modern-input';
        bAmt.placeholder = row.isPendingBaf ? '0.00 or BAF ₱' : 'BAF ₱';
        bAmt.value = row.bafAmount;
        bAmt.readOnly = !canEdit;
        bAmt.setAttribute('aria-label', `${row.customerName}, ${row.serviceName} BAF amount`);

        const bFuel = document.createElement('input');
        bFuel.type = 'text';
        bFuel.inputMode = 'decimal';
        bFuel.autocomplete = 'off';
        bFuel.className = 'modern-input';
        bFuel.placeholder = 'Fuel L';
        bFuel.title = 'Optional fuel factor (L) for weekly BAF fuel adjustment (e.g. 350, 310, 525)';
        bFuel.value = row.bafFuelFactor ?? '';
        bFuel.readOnly = !canEdit;
        bFuel.setAttribute('aria-label', `${row.customerName}, ${row.serviceName} BAF fuel factor liters`);

        bafTop.append(bAmt, bFuel);

        const bDate = document.createElement('input');
        bDate.type = 'date';
        bDate.className = 'modern-input rate-compact-date';
        bDate.min = '1900-01-02';
        bDate.step = '7';
        bDate.max = '9998-12-31';
        bDate.value = row.bafEffectiveDate;
        bDate.readOnly = !canEdit;
        bDate.setAttribute('aria-label', `${row.customerName}, ${row.serviceName} BAF effective date (Tuesday)`);

        row.bDateInput = bDate;
        row.bAmtInput = bAmt;
        row.bFuelInput = bFuel;

        const bMeta = document.createElement('small');
        bMeta.className = 'rate-cell-sub ui-caption ui-muted';
        bMeta.textContent = row.bafBaselineDate
            ? `Prev: ${row.bafBaselineDate} · ₱${row.bafStoredAmountText ?? ''}`
            : 'No previous BAF rate';
        bafCell.append(bafTop, bDate, bMeta);
        if (row.bafWaiveMinimumHours) {
            const bTip = document.createElement('small');
            bTip.className = 'rate-cell-sub ui-caption ui-muted';
            bTip.textContent = 'Heads-up: exact BAF hrs (no 1-hr min)';
            bafCell.append(bTip);
        }

        // Col 5: Status cell
        const actionCell = addCell(tr, '');
        row.status = document.createElement('span');
        row.status.className = 'ui-caption';
        actionCell.append(row.status);
        const discard = document.createElement('button');
        discard.type = 'button';
        discard.className = 'rate-discard';
        discard.textContent = 'Remove';
        discard.addEventListener('click', () => {
            rows.splice(rows.indexOf(row), 1);
            dirty = true;
            renderPage();
        });
        row.discard = discard;
        actionCell.append(discard);

        const onInput = () => {
            if (!canEdit) return;
            row.tariffEffectiveDate = tDate.value;
            row.tariffAmount = tAmt.value.trim();
            row.tariffFuelFactor = tFuel.value.trim();
            row.bafEffectiveDate = bDate.value;
            row.bafAmount = bAmt.value.trim();
            row.bafFuelFactor = bFuel.value.trim();
            dirty = true;
            syncCombinedRowClasses(row, tr);
            updateCountsOnly();
        };
        [tDate, tAmt, tFuel, bDate, bAmt, bFuel].forEach(el => el.addEventListener('input', onInput));

        row.element = tr;
        syncCombinedRowClasses(row, tr);
        return tr;
    }

    function syncCombinedRowClasses(row, tr) {
        const tChanged = combinedTariffChanged(row);
        const bChanged = combinedBafChanged(row);
        const modified = tChanged || bChanged;

        const tAmtNorm = normalizeAmount(row.tariffAmount);
        const tHasAmt = tAmtNorm !== '';
        const tValid = !tHasAmt || (validDate(row.tariffEffectiveDate) && scaled(tAmtNorm) !== null && (!model.scheduleId || Number(tAmtNorm) > 0));
        row.tDateInput.setAttribute('aria-invalid', String(tHasAmt && !validDate(row.tariffEffectiveDate)));
        row.tAmtInput.setAttribute('aria-invalid', String(tHasAmt && (scaled(tAmtNorm) === null || (model.scheduleId && Number(tAmtNorm) <= 0))));
        row.tAmtInput.classList.toggle('rate-cell-new', tChanged && !row.tariffExistingRateId);
        row.tAmtInput.classList.toggle('rate-cell-changed', tChanged && !!row.tariffExistingRateId);

        const bAmtNorm = normalizeAmount(row.bafAmount);
        const bHasAmt = bAmtNorm !== '';
        const bValid = !bHasAmt || (isTuesday(row.bafEffectiveDate) && scaled(bAmtNorm) !== null);
        row.bDateInput.setAttribute('aria-invalid', String(bHasAmt && !isTuesday(row.bafEffectiveDate)));
        row.bAmtInput.setAttribute('aria-invalid', String(bHasAmt && scaled(bAmtNorm) === null));
        row.bAmtInput.classList.toggle('rate-cell-new', bChanged && !row.bafExistingRateId);
        row.bAmtInput.classList.toggle('rate-cell-changed', bChanged && !!row.bafExistingRateId);

        const isNew = (tChanged && !row.tariffExistingRateId) || (bChanged && !row.bafExistingRateId);
        tr.classList.toggle('rate-row-new', modified && isNew);
        tr.classList.toggle('rate-row-changed', modified && !isNew);
        row.discard.hidden = !canEdit || !row.isAdded;

        const statuses = [];
        if (!tValid || !bValid) {
            statuses.push(!tValid ? 'Check Basic' : 'Check BAF (Tue)');
        } else {
            if (tChanged) statuses.push(`Basic: ${!row.tariffExistingRateId ? 'New' : 'Correction'}`);
            else if (row.isPendingTariff) statuses.push('Basic: Pending');
            if (bChanged) statuses.push(`BAF: ${!row.bafExistingRateId ? 'New' : 'Correction'}`);
            else if (row.isPendingBaf) statuses.push('BAF: Pending');
        }
        row.status.textContent = statuses.length ? statuses.join(' · ') : 'Up to date';
    }

    function updateCountsOnly() {
        const matched = rows.filter(rowVisible);
        const totalChanged = rows.filter(rowChanged).length;
        const hiddenChanges = rows.filter(r => rowChanged(r) && !rowVisible(r)).length;
        document.getElementById('rateCounts').textContent = `${matched.length} matching · ${totalChanged} changed · ${hiddenChanges} hidden changes`;
    }

    function renderPage() {
        const matched = rows.filter(rowVisible);
        const totalPages = Math.max(1, Math.ceil(matched.length / PAGE_SIZE));
        if (currentPage > totalPages) currentPage = totalPages;
        const start = (currentPage - 1) * PAGE_SIZE;
        const pageRows = matched.slice(start, start + PAGE_SIZE);

        body.replaceChildren();
        const fragment = document.createDocumentFragment();
        if (pageRows.length === 0) {
            const emptyTr = document.createElement('tr');
            const td = document.createElement('td');
            td.colSpan = isCombined ? 5 : 6;
            td.className = 'ui-caption ui-muted';
            td.textContent = 'No matching rate rows. Adjust filters or click "+ Add new rates".';
            emptyTr.append(td);
            fragment.append(emptyTr);
        } else {
            pageRows.forEach(row => {
                fragment.append(isCombined ? createCombinedRowElement(row) : createSingleRowElement(row, pageRows));
            });
        }
        body.append(fragment);

        if (paginationEl) {
            paginationEl.hidden = totalPages <= 1;
            prevPageBtn.disabled = currentPage <= 1;
            nextPageBtn.disabled = currentPage >= totalPages;
            pageLabelEl.textContent = `Page ${currentPage} of ${totalPages} (${matched.length} rows)`;
        }
        updateCountsOnly();
    }

    prevPageBtn?.addEventListener('click', () => {
        if (currentPage > 1) { currentPage--; renderPage(); }
    });
    nextPageBtn?.addEventListener('click', () => {
        currentPage++; renderPage();
    });

    const resetAndRender = () => { currentPage = 1; renderPage(); };
    $(filters).on('change', resetAndRender);
    if (vesselTypeFilter) $(vesselTypeFilter).on('change', resetAndRender);
    [search, changedOnly, pendingOnly].filter(Boolean).forEach(control => control.addEventListener('input', resetAndRender));

    $(filters[1]).on('change', () => {
        const terminal = filters[2];
        const previous = terminal.value;
        terminal.replaceChildren(new Option('All terminals', ''));
        model.terminals
            .filter(item => !filters[1].value || item.portId === Number(filters[1].value))
            .forEach(item => terminal.add(new Option(item.name, item.id)));
        terminal.value = Array.from(terminal.options).some(option => option.value === previous) ? previous : '';
        window.refreshModernSelect?.($(terminal));
        $(terminal).trigger('change');
        resetAndRender();
    });

    // Apply initial selections from query/schedule context
    if (model.selectedCustomerId) {
        filters[0].value = String(model.selectedCustomerId);
        window.refreshModernSelect?.($(filters[0]));
    }
    if (model.selectedPortId) {
        filters[1].value = String(model.selectedPortId);
        window.refreshModernSelect?.($(filters[1]));
        const terminal = filters[2];
        terminal.replaceChildren(new Option('All terminals', ''));
        model.terminals
            .filter(item => item.portId === Number(filters[1].value))
            .forEach(item => terminal.add(new Option(item.name, item.id)));
        if (model.selectedTerminalId) terminal.value = String(model.selectedTerminalId);
        window.refreshModernSelect?.($(terminal));
    } else if (model.selectedTerminalId) {
        filters[2].value = String(model.selectedTerminalId);
        window.refreshModernSelect?.($(filters[2]));
    }
    if (model.selectedServiceId) {
        filters[3].value = String(model.selectedServiceId);
        window.refreshModernSelect?.($(filters[3]));
    }
    if (vesselTypeFilter && model.selectedVesselType) {
        vesselTypeFilter.value = model.selectedVesselType;
        window.refreshModernSelect?.($(vesselTypeFilter));
    }

    // Seed single-mode row when navigated from a legacy link with all 4 IDs
    if (!isCombined && canEdit && model.selectedCustomerId && model.selectedPortId && model.selectedTerminalId && model.selectedServiceId) {
        const seedVesselType = model.kind === 1 ? (model.selectedVesselType || null) : null;
        const existingRow = rows.find(r => r.customerId === Number(model.selectedCustomerId)
            && r.portId === Number(model.selectedPortId)
            && r.terminalId === Number(model.selectedTerminalId)
            && r.serviceId === Number(model.selectedServiceId)
            && (model.kind !== 1 || (r.vesselType || null) === seedVesselType));
        if (!existingRow) {
            const customer = model.customers.find(item => item.id === Number(model.selectedCustomerId));
            const port = model.ports.find(item => item.id === Number(model.selectedPortId));
            const terminal = model.terminals.find(item => item.id === Number(model.selectedTerminalId));
            const service = model.services.find(item => item.id === Number(model.selectedServiceId));
            if (customer && port && terminal && service && terminal.portId === port.id) {
                const initialAmt = model.initialAmount != null ? String(model.initialAmount) : '';
                rows.unshift({
                    customerId: customer.id, customerCode: customer.code, customerName: customer.name,
                    portId: port.id, portName: port.name,
                    terminalId: terminal.id, terminalName: terminal.name,
                    serviceId: service.id, serviceName: service.name,
                    vesselType: seedVesselType,
                    effectiveDate: model.asOfDate, amount: initialAmt,
                    originalAmount: '', originalDate: model.asOfDate
                });
                dirty = true;
            }
        } else if (model.initialAmount != null && (!existingRow.amount || scaled(existingRow.amount) === null)) {
            existingRow.amount = String(model.initialAmount);
            dirty = true;
        }
    }

    // Collapsible secondary filters toggle
    const moreFiltersBtn = document.getElementById('rateToggleMoreFilters');
    const moreFiltersRow = document.getElementById('rateMoreFiltersRow');
    if (moreFiltersBtn && moreFiltersRow) {
        if (model.selectedTerminalId || model.selectedServiceId || model.selectedVesselType) {
            moreFiltersRow.hidden = false;
            moreFiltersBtn.setAttribute('aria-expanded', 'true');
        }
        moreFiltersBtn.addEventListener('click', () => {
            const expanded = moreFiltersRow.hidden;
            moreFiltersRow.hidden = !expanded;
            moreFiltersBtn.setAttribute('aria-expanded', String(expanded));
        });
    }

    // Schedule Focus Mode: toggle full workspace filters & exports
    const toggleFullWorkspaceBtn = document.getElementById('rateToggleFullWorkspace');
    const workspaceControlsEl = document.getElementById('rateWorkspaceControls');
    const exportsDisclosureEl = document.getElementById('rateExportsDisclosure');
    if (toggleFullWorkspaceBtn && workspaceControlsEl) {
        toggleFullWorkspaceBtn.addEventListener('click', () => {
            const showFull = workspaceControlsEl.hidden;
            workspaceControlsEl.hidden = !showFull;
            if (exportsDisclosureEl) exportsDisclosureEl.hidden = !showFull;
            toggleFullWorkspaceBtn.setAttribute('aria-expanded', String(showFull));
            toggleFullWorkspaceBtn.innerHTML = showFull
                ? '<span class="material-symbols-outlined" aria-hidden="true">unfold_less</span> Back to booking focus'
                : '<span class="material-symbols-outlined" aria-hidden="true">tune</span> Show all rates &amp; filters';
        });
    }

    // Guided 3-Step "+ Add New Rates" Wizard Modal
    const addModalEl = document.getElementById('addRatesWizardModal');
    if (addModalEl && canEdit) {
        const wizCustomer = document.getElementById('addWizCustomer');
        const wizPort = document.getElementById('addWizPort');
        const wizTerminal = document.getElementById('addWizTerminal');
        const wizVesselPills = addModalEl.querySelectorAll('[data-vessel-choice]');
        const wizServiceSearch = document.getElementById('addWizServiceSearch');
        const wizServiceList = document.getElementById('addWizServiceList');
        const wizEntryRows = document.getElementById('addWizEntryRows');
        const wizError = document.getElementById('addWizardError');
        const wizBack = document.getElementById('addWizBack');
        const wizNext = document.getElementById('addWizNext');
        const wizCommit = document.getElementById('addWizCommit');
        const wizStep2Recap = document.getElementById('addWizStep2Recap');
        const wizStep3Recap = document.getElementById('addWizStep3Recap');
        const wizStepItems = addModalEl.querySelectorAll('[data-add-step-indicator]');
        const wizStepPanes = addModalEl.querySelectorAll('[data-add-pane]');
        const wizTariffDate = document.getElementById('addWizTariffDate');
        const wizBafDate = document.getElementById('addWizBafDate');
        const wizSingleDate = document.getElementById('addWizSingleDate');

        if (wizBafDate) wizBafDate.value = bafCycleStart(model.asOfDate);

        let addStep = 1;
        let selectedVessel = '';
        let selectedServiceIds = new Set();

        function showWizError(msg) {
            if (!wizError) return;
            wizError.textContent = msg || '';
            wizError.hidden = !msg;
        }

        function refreshWizTerminals(portId, keepTerminalId) {
            wizTerminal.replaceChildren(new Option(portId ? 'Select terminal...' : 'Select port first...', ''));
            if (portId) {
                model.terminals
                    .filter(t => t.portId === Number(portId))
                    .forEach(t => wizTerminal.add(new Option(t.name, t.id)));
                if (keepTerminalId && Array.from(wizTerminal.options).some(o => o.value === String(keepTerminalId))) {
                    wizTerminal.value = String(keepTerminalId);
                }
            }
            window.refreshModernSelect?.($(wizTerminal));
        }

        $(wizPort).on('change', () => {
            refreshWizTerminals(wizPort.value, null);
        });

        wizVesselPills.forEach(pill => {
            pill.addEventListener('click', () => {
                selectedVessel = pill.dataset.vesselChoice || '';
                wizVesselPills.forEach(p => {
                    const active = p === pill;
                    p.classList.toggle('is-selected', active);
                    p.setAttribute('aria-checked', String(active));
                });
            });
        });

        function getWizSelection() {
            const customer = model.customers.find(c => c.id === Number(wizCustomer.value));
            const port = model.ports.find(p => p.id === Number(wizPort.value));
            const terminal = model.terminals.find(t => t.id === Number(wizTerminal.value));
            const vesselType = (isCombined || model.kind === 1) && (selectedVessel === 'LOCAL' || selectedVessel === 'FOREIGN')
                ? selectedVessel
                : null;
            return { customer, port, terminal, vesselType };
        }

        function findExistingRow(customerId, terminalId, serviceId, vesselType) {
            return rows.find(r => r.customerId === customerId
                && r.terminalId === terminalId
                && r.serviceId === serviceId
                && ((isCombined || model.kind === 1) ? (r.vesselType || null) === vesselType : true));
        }

        function renderServiceChoices() {
            const { customer, port, terminal, vesselType } = getWizSelection();
            const query = (wizServiceSearch?.value || '').trim().toLowerCase();
            if (wizStep2Recap && customer && port && terminal) {
                const vLabel = (isCombined || model.kind === 1) ? ` · ${formatVesselType(vesselType)}` : '';
                wizStep2Recap.innerHTML = `<strong>${escape(customer.code)} · ${escape(customer.name)}</strong> — ${escape(port.name)} / ${escape(terminal.name)}${escape(vLabel)}`;
            }

            wizServiceList.replaceChildren();
            const filtered = model.services.filter(s => !query || s.name.toLowerCase().includes(query));
            if (filtered.length === 0) {
                const empty = document.createElement('p');
                empty.className = 'ui-caption ui-muted mb-0';
                empty.textContent = 'No matching services.';
                wizServiceList.append(empty);
                return;
            }

            const frag = document.createDocumentFragment();
            filtered.forEach(svc => {
                const existing = customer && terminal ? findExistingRow(customer.id, terminal.id, svc.id, vesselType) : null;
                const label = document.createElement('label');
                label.className = 'rate-service-option' + (selectedServiceIds.has(svc.id) ? ' is-selected' : '');
                const cb = document.createElement('input');
                cb.type = 'checkbox';
                cb.checked = selectedServiceIds.has(svc.id);
                cb.addEventListener('change', () => {
                    if (cb.checked) selectedServiceIds.add(svc.id);
                    else selectedServiceIds.delete(svc.id);
                    label.classList.toggle('is-selected', cb.checked);
                    showWizError('');
                });
                const textWrap = document.createElement('span');
                textWrap.className = 'rate-service-option-copy';
                const nameEl = document.createElement('strong');
                nameEl.textContent = svc.name;
                textWrap.append(nameEl);
                if (existing) {
                    const tag = document.createElement('small');
                    tag.className = 'ui-caption ui-muted';
                    tag.textContent = 'Already in table (will update)';
                    textWrap.append(tag);
                }
                label.append(cb, textWrap);
                frag.append(label);
            });
            wizServiceList.append(frag);
        }

        function renderEntryRows() {
            const { customer, port, terminal, vesselType } = getWizSelection();
            if (wizStep3Recap && customer && port && terminal) {
                const vLabel = (isCombined || model.kind === 1) ? ` · ${formatVesselType(vesselType)}` : '';
                wizStep3Recap.innerHTML = `<strong>${escape(customer.name)}</strong> · ${escape(port.name)} / ${escape(terminal.name)}${escape(vLabel)} · ${selectedServiceIds.size} service(s)`;
            }

            wizEntryRows.replaceChildren();
            const chosenServices = model.services.filter(s => selectedServiceIds.has(s.id));
            const frag = document.createDocumentFragment();

            chosenServices.forEach(svc => {
                const existing = customer && terminal ? findExistingRow(customer.id, terminal.id, svc.id, vesselType) : null;
                const rowEl = document.createElement('div');
                rowEl.className = 'rate-wizard-entry-row';
                rowEl.dataset.serviceId = String(svc.id);

                const nameCol = document.createElement('div');
                nameCol.className = 'rate-wizard-entry-name';
                const strong = document.createElement('strong');
                strong.textContent = svc.name;
                nameCol.append(strong);
                if (existing) {
                    const hint = document.createElement('small');
                    hint.className = 'ui-caption ui-muted';
                    hint.textContent = 'Updates existing row';
                    nameCol.append(hint);
                }
                rowEl.append(nameCol);

                if (isCombined) {
                    const tInput = document.createElement('input');
                    tInput.type = 'text';
                    tInput.inputMode = 'decimal';
                    tInput.autocomplete = 'off';
                    tInput.className = 'modern-input js-wiz-tariff';
                    tInput.placeholder = 'Basic (Tariff ₱)';
                    tInput.value = existing ? (existing.tariffAmount || '') : '';
                    tInput.setAttribute('aria-label', `${svc.name} Basic amount`);

                    const bInput = document.createElement('input');
                    bInput.type = 'text';
                    bInput.inputMode = 'decimal';
                    bInput.autocomplete = 'off';
                    bInput.className = 'modern-input js-wiz-baf';
                    bInput.placeholder = 'BAF ₱ (or 0)';
                    bInput.value = existing ? (existing.bafAmount || '') : '';
                    bInput.setAttribute('aria-label', `${svc.name} BAF amount`);

                    const fInput = document.createElement('input');
                    fInput.type = 'text';
                    fInput.inputMode = 'decimal';
                    fInput.autocomplete = 'off';
                    fInput.className = 'modern-input js-wiz-fuel';
                    fInput.placeholder = 'Fuel L (opt.)';
                    fInput.value = existing ? (existing.bafFuelFactor || '') : '';
                    fInput.setAttribute('aria-label', `${svc.name} Fuel liters`);

                    rowEl.append(tInput, bInput, fInput);
                } else {
                    const aInput = document.createElement('input');
                    aInput.type = 'text';
                    aInput.inputMode = 'decimal';
                    aInput.autocomplete = 'off';
                    aInput.className = 'modern-input js-wiz-single';
                    aInput.placeholder = `${model.kind === 2 ? 'BAF' : 'Tariff'} amount (₱)`;
                    aInput.value = existing ? (existing.amount || '') : '';
                    aInput.setAttribute('aria-label', `${svc.name} amount`);

                    const fInput = document.createElement('input');
                    fInput.type = 'text';
                    fInput.inputMode = 'decimal';
                    fInput.autocomplete = 'off';
                    fInput.className = 'modern-input js-wiz-fuel';
                    fInput.placeholder = 'Fuel L (opt.)';
                    fInput.value = existing ? (existing.fuelFactor || '') : '';
                    fInput.setAttribute('aria-label', `${svc.name} Fuel liters`);

                    rowEl.append(aInput, fInput);
                }
                frag.append(rowEl);
            });
            wizEntryRows.append(frag);
            wizEntryRows.querySelector('input')?.focus();
        }

        function setAddStep(targetStep) {
            showWizError('');
            if (targetStep >= 2) {
                const { customer, port, terminal } = getWizSelection();
                if (!customer || !port || !terminal) {
                    showWizError('Please select a Customer, Port, and Terminal first.');
                    return;
                }
            }
            if (targetStep >= 3 && selectedServiceIds.size === 0) {
                showWizError('Please select at least one service to add.');
                return;
            }

            addStep = Math.max(1, Math.min(3, targetStep));
            wizStepPanes.forEach(p => { p.hidden = Number(p.dataset.addPane) !== addStep; });
            wizStepItems.forEach(item => {
                const n = Number(item.dataset.addStepIndicator);
                item.classList.toggle('is-active', n === addStep);
                item.classList.toggle('is-done', n < addStep);
            });
            wizBack.hidden = addStep === 1;
            wizNext.hidden = addStep === 3;
            wizCommit.hidden = addStep !== 3;
            if (addStep === 1) {
                wizNext.querySelector('span').textContent = 'Next: Select services';
            } else if (addStep === 2) {
                wizNext.querySelector('span').textContent = 'Next: Enter rates';
                renderServiceChoices();
            } else if (addStep === 3) {
                renderEntryRows();
            }
        }

        wizBack.addEventListener('click', () => setAddStep(addStep - 1));
        wizNext.addEventListener('click', () => setAddStep(addStep + 1));
        addModalEl.querySelectorAll('[data-add-goto]').forEach(btn => {
            btn.addEventListener('click', () => setAddStep(Number(btn.dataset.addGoto)));
        });

        wizServiceSearch?.addEventListener('input', renderServiceChoices);
        document.getElementById('addWizSelectCommon')?.addEventListener('click', () => {
            model.services.forEach(s => {
                const n = s.name.toUpperCase();
                if (n === 'DOCKING' || n === 'UNDOCKING') selectedServiceIds.add(s.id);
            });
            renderServiceChoices();
        });
        document.getElementById('addWizSelectAll')?.addEventListener('click', () => {
            model.services.forEach(s => selectedServiceIds.add(s.id));
            renderServiceChoices();
        });
        document.getElementById('addWizClearServices')?.addEventListener('click', () => {
            selectedServiceIds.clear();
            renderServiceChoices();
        });

        wizCommit.addEventListener('click', () => {
            const { customer, port, terminal, vesselType } = getWizSelection();
            if (!customer || !port || !terminal) return;

            const tDateVal = wizTariffDate?.value || model.asOfDate;
            const bDateVal = wizBafDate?.value || bafCycleStart(model.asOfDate);
            const sDateVal = wizSingleDate?.value || model.asOfDate;

            if (isCombined) {
                if (!validDate(tDateVal)) {
                    showWizError('Please choose a valid Basic effective date.');
                    return;
                }
                if (!isTuesday(bDateVal)) {
                    showWizError('BAF effective date must be a Tuesday.');
                    return;
                }
            } else if (!validDate(sDateVal)) {
                showWizError('Please choose a valid effective date.');
                return;
            }

            const entryNodes = Array.from(wizEntryRows.querySelectorAll('.rate-wizard-entry-row'));
            let addedCount = 0;

            entryNodes.forEach(node => {
                const serviceId = Number(node.dataset.serviceId);
                const service = model.services.find(s => s.id === serviceId);
                if (!service) return;

                const existing = findExistingRow(customer.id, terminal.id, service.id, vesselType);
                if (isCombined) {
                    const tVal = normalizeAmount(node.querySelector('.js-wiz-tariff')?.value || '');
                    const bVal = normalizeAmount(node.querySelector('.js-wiz-baf')?.value || '');
                    const fVal = (node.querySelector('.js-wiz-fuel')?.value || '').trim();
                    if (existing) {
                        if (tVal !== '') { existing.tariffAmount = tVal; existing.tariffEffectiveDate = tDateVal; }
                        if (bVal !== '') { existing.bafAmount = bVal; existing.bafEffectiveDate = bDateVal; }
                        if (fVal !== '') { existing.bafFuelFactor = fVal; }
                    } else {
                        rows.unshift({
                            customerId: customer.id, customerCode: customer.code, customerName: customer.name,
                            portId: port.id, portName: port.name,
                            terminalId: terminal.id, terminalName: terminal.name,
                            serviceId: service.id, serviceName: service.name,
                            vesselType,
                            tariffEffectiveDate: tDateVal, tariffAmount: tVal, tariffFuelFactor: '',
                            bafEffectiveDate: bDateVal, bafAmount: bVal, bafFuelFactor: fVal,
                            isPendingTariff: tVal === '', isPendingBaf: bVal === '', isAdded: true
                        });
                    }
                    addedCount++;
                } else {
                    const aVal = normalizeAmount(node.querySelector('.js-wiz-single')?.value || '');
                    const fVal = (node.querySelector('.js-wiz-fuel')?.value || '').trim();
                    if (existing) {
                        if (aVal !== '') { existing.amount = aVal; existing.effectiveDate = sDateVal; }
                        if (fVal !== '') { existing.fuelFactor = fVal; }
                    } else {
                        rows.unshift({
                            customerId: customer.id, customerCode: customer.code, customerName: customer.name,
                            portId: port.id, portName: port.name,
                            terminalId: terminal.id, terminalName: terminal.name,
                            serviceId: service.id, serviceName: service.name,
                            vesselType: model.kind === 1 ? vesselType : null,
                            effectiveDate: sDateVal, amount: aVal, fuelFactor: fVal,
                            originalAmount: '', originalDate: sDateVal
                        });
                    }
                    addedCount++;
                }
            });

            // Filter editor directly to this customer & location so the new rows are immediately visible
            filters[0].value = String(customer.id);
            window.refreshModernSelect?.($(filters[0]));
            filters[1].value = String(port.id);
            window.refreshModernSelect?.($(filters[1]));
            const filterTerm = filters[2];
            filterTerm.replaceChildren(new Option('All terminals', ''));
            model.terminals.filter(t => t.portId === port.id).forEach(t => filterTerm.add(new Option(t.name, t.id)));
            filterTerm.value = String(terminal.id);
            window.refreshModernSelect?.($(filterTerm));
            filters[3].value = '';
            window.refreshModernSelect?.($(filters[3]));
            if (search) search.value = '';
            if (pendingOnly) pendingOnly.checked = false;

            currentPage = 1;
            dirty = true;
            showError('');
            renderPage();

            const modalInstance = bootstrap.Modal.getInstance(addModalEl);
            modalInstance?.hide();

            if (typeof ModernAlert !== 'undefined') {
                ModernAlert.success(`Added ${addedCount} rate row(s) for ${customer.name}. Review below and click Save or Approve when ready.`);
            }
        });

        addModalEl.addEventListener('show.bs.modal', () => {
            selectedServiceIds.clear();
            if (wizServiceSearch) wizServiceSearch.value = '';
            if (filters[0].value) {
                wizCustomer.value = filters[0].value;
                window.refreshModernSelect?.($(wizCustomer));
            }
            if (filters[1].value) {
                wizPort.value = filters[1].value;
                window.refreshModernSelect?.($(wizPort));
                refreshWizTerminals(filters[1].value, filters[2].value);
            }
            if (wizBafDate) wizBafDate.value = bafCycleStart(model.asOfDate);
            setAddStep(1);
        });
    }

    function collectBatchPayload(action) {
        if (!isCombined) {
            const selected = rows.filter(row => model.id || singleChanged(row));
            if (!selected.length) {
                return { error: 'Edit an amount or effective date, or add a new rate first.' };
            }
            const invalid = selected.find(row => !validDate(row.effectiveDate) || scaled(row.amount) === null || !parseFuelFactor(row.fuelFactor).valid);
            if (invalid) {
                return { error: 'Correct invalid dates, amounts, and fuel factors before saving. Hidden edited rows are included.' };
            }
            const keys = new Set();
            for (const row of selected) {
                const key = [row.customerId, row.terminalId, row.serviceId, row.effectiveDate, model.kind === 1 ? (row.vesselType || '') : ''].join('|');
                if (keys.has(key)) {
                    return { error: 'Duplicate customer, terminal, service, vessel type and effective date. Each combination/date must occur once.' };
                }
                keys.add(key);
            }
            const mapped = selected.map(row => ({
                customerId: row.customerId, portId: row.portId, terminalId: row.terminalId, serviceId: row.serviceId,
                vesselType: model.kind === 1 ? (row.vesselType ?? null) : null,
                fuelFactorLiters: parseFuelFactor(row.fuelFactor).value,
                effectiveDate: row.effectiveDate, amount: normalizeAmount(row.amount),
                sourceScheduleId: row.sourceScheduleId ?? model.scheduleId ?? null,
                sourceServiceEntryId: row.sourceServiceEntryId ?? null,
                sourceRevision: row.sourceRevision ?? null
            }));
            return {
                action,
                scheduleId: model.scheduleId ?? null,
                tariffId: model.kind === 1 ? model.id : null,
                bafId: model.kind === 2 ? model.id : null,
                requireTuesdayForBaf: model.scheduleId != null,
                tariffRows: model.kind === 1 ? mapped : [],
                bafRows: model.kind === 2 ? mapped : []
            };
        }

        const tariffRows = [];
        const bafRows = [];
        const tKeys = new Set();
        const bSeen = new Map();

        for (const row of rows) {
            if (combinedTariffChanged(row)) {
                const amt = normalizeAmount(row.tariffAmount);
                const tFuelParsed = parseFuelFactor(row.tariffFuelFactor);
                if (!validDate(row.tariffEffectiveDate) || scaled(amt) === null || !tFuelParsed.valid || (model.scheduleId && Number(amt) <= 0)) {
                    return { error: `Check Basic date/amount/fuel for ${row.customerName} · ${row.serviceName}.` };
                }
                const key = [row.customerId, row.terminalId, row.serviceId, row.tariffEffectiveDate, row.vesselType || ''].join('|');
                if (tKeys.has(key)) return { error: 'Duplicate Basic customer, terminal, service, vessel type and effective date.' };
                tKeys.add(key);
                tariffRows.push({
                    customerId: row.customerId, portId: row.portId, terminalId: row.terminalId, serviceId: row.serviceId,
                    vesselType: row.vesselType ?? null,
                    fuelFactorLiters: tFuelParsed.value,
                    effectiveDate: row.tariffEffectiveDate, amount: amt,
                    sourceScheduleId: row.sourceScheduleId ?? model.scheduleId ?? null,
                    sourceServiceEntryId: row.sourceServiceEntryId ?? null,
                    sourceRevision: row.sourceRevision ?? null
                });
            }
            if (combinedBafChanged(row)) {
                const amt = normalizeAmount(row.bafAmount);
                const bFuelParsed = parseFuelFactor(row.bafFuelFactor);
                if (!isTuesday(row.bafEffectiveDate) || scaled(amt) === null || !bFuelParsed.valid) {
                    return { error: `Check BAF Tuesday date/amount/fuel for ${row.customerName} · ${row.serviceName}.` };
                }
                const key = [row.customerId, row.terminalId, row.serviceId, row.bafEffectiveDate].join('|');
                const existingBaf = bSeen.get(key);
                if (existingBaf) {
                    if (scaled(existingBaf.amount) !== scaled(amt)) {
                        return { error: `Conflicting BAF amounts entered for ${row.customerName} · ${row.serviceName} on ${row.bafEffectiveDate}.` };
                    }
                    continue;
                }
                const bafItem = {
                    customerId: row.customerId, portId: row.portId, terminalId: row.terminalId, serviceId: row.serviceId,
                    fuelFactorLiters: bFuelParsed.value,
                    effectiveDate: row.bafEffectiveDate, amount: amt,
                    sourceScheduleId: row.sourceScheduleId ?? model.scheduleId ?? null,
                    sourceServiceEntryId: row.sourceServiceEntryId ?? null,
                    sourceRevision: row.sourceRevision ?? null
                };
                bSeen.set(key, bafItem);
                bafRows.push(bafItem);
            }
        }

        if (!tariffRows.length && !bafRows.length) {
            return { error: 'Enter or modify at least one Basic or BAF rate before continuing.' };
        }

        return {
            action,
            scheduleId: model.scheduleId ?? null,
            requireTuesdayForBaf: true,
            tariffRows,
            bafRows
        };
    }

    async function runBatchAction(action) {
        if (saving) return;
        const payload = collectBatchPayload(action);
        if (payload.error) {
            showError(payload.error);
            return;
        }

        saving = true;
        [saveBtn, submitBtn, approveBtn].filter(Boolean).forEach(b => { b.disabled = true; });
        showError('');
        const token = editor.querySelector('[name="__RequestVerificationToken"]').value;

        try {
            if (action === 'draft' && !isCombined) {
                const response = await fetch(editor.dataset.saveUrl, {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', RequestVerificationToken: token },
                    body: JSON.stringify({ id: model.id, kind: model.kind, rows: model.kind === 1 ? payload.tariffRows : payload.bafRows })
                });
                if (response.redirected) throw new Error('Your session may have expired. Sign in again and retry.');
                const result = await response.json();
                if (!response.ok || !result.url) throw new Error(result.message || 'The draft could not be saved.');
                dirty = false;
                window.location.assign(result.url);
                return;
            }

            if (action === 'submit' || action === 'approve') {
                const previewResp = await fetch(editor.dataset.previewUrl, {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', RequestVerificationToken: token },
                    body: JSON.stringify(payload)
                });
                if (previewResp.redirected) throw new Error('Your session may have expired. Sign in again and retry.');
                const preview = await previewResp.json();
                if (!previewResp.ok || !preview.fingerprint) throw new Error(preview.message || 'Could not prepare rate comparison.');

                const rowsHtml = preview.items.map(item => `
                    <tr>
                        <td><strong>${escape(item.customerName)}</strong><br><small>${escape(item.serviceName)} · ${escape(item.kindLabel)}${item.kind === 1 ? ' · ' + escape(formatVesselType(item.vesselType)) : ''}</small></td>
                        <td>${escape(item.effectiveDate)}</td>
                        <td>${escape(formatMoney(item.storedAmount))}</td>
                        <td><strong>${escape(formatMoney(item.amount))}</strong><br><small>${escape(item.change)}</small></td>
                    </tr>`).join('');

                const isApprove = action === 'approve';
                const confirmation = await ModernAlert.confirm({
                    title: isApprove ? `Save & approve ${preview.items.length} rate(s)?` : `Submit ${preview.items.length} rate(s) for approval?`,
                    html: `<div class="schedule-batch-preview">
                        <p class="ui-caption ui-muted" style="margin-bottom: .75rem; text-align: left;">
                            ${isApprove
                                ? 'These rates will become active immediately in the rate tables and recalculate eligible unbilled tickets.'
                                : 'Submits these rates to an authorized approver without changing live rates yet.'}
                        </p>
                        <table class="schedule-confirm-table">
                            <thead><tr><th>Customer / Service</th><th>Effective</th><th>Previous</th><th>Proposed</th></tr></thead>
                            <tbody>${rowsHtml}</tbody>
                        </table>
                    </div>`,
                    icon: 'question',
                    confirmText: isApprove ? 'Save & approve' : 'Submit for approval',
                    cancelText: 'Keep editing'
                });
                if (!confirmation.isConfirmed) return;
                payload.fingerprint = preview.fingerprint;
                ModernAlert.showLoading(isApprove ? 'Activating rates…' : 'Submitting rates…');
            }

            const saveResp = await fetch(editor.dataset.batchSaveUrl, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', RequestVerificationToken: token },
                body: JSON.stringify(payload)
            });
            if (saveResp.redirected) throw new Error('Your session may have expired. Sign in again and retry.');
            const saved = await saveResp.json();
            if (!saveResp.ok || !saved.success) throw new Error(saved.message || 'The rate update could not be saved.');

            dirty = false;
            const targetUrl = (action !== 'draft' && editor.dataset.returnUrl) ? editor.dataset.returnUrl : saved.url;
            if (targetUrl) {
                window.location.assign(targetUrl);
            } else {
                window.location.reload();
            }
        } catch (failure) {
            ModernAlert.close();
            showError(failure.message || 'The rate update could not be saved. Your edits remain here.');
        } finally {
            saving = false;
            [saveBtn, submitBtn, approveBtn].filter(Boolean).forEach(b => { b.disabled = false; });
        }
    }

    saveBtn?.addEventListener('click', () => runBatchAction('draft'));
    submitBtn?.addEventListener('click', () => runBatchAction('submit'));
    approveBtn?.addEventListener('click', () => runBatchAction('approve'));

    window.addEventListener('beforeunload', event => {
        if (dirty) {
            event.preventDefault();
            event.returnValue = '';
        }
    });

    renderPage();
})();
