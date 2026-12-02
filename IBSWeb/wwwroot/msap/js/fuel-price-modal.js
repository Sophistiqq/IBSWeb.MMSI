(() => {
    'use strict';

    const form = document.getElementById('fuelPriceModalForm');
    if (!form) return;

    const dateInput = document.getElementById('fuelModalDate');
    const deltaInput = document.getElementById('fuelModalDelta');
    const remarksInput = document.getElementById('fuelModalRemarks');
    const newCumEl = document.getElementById('fuelModalNewCumulative');
    const submitBtn = document.getElementById('fuelModalSubmitBtn');
    const currentCumulative = Number(form.dataset.currentCumulative || '0');
    let submitting = false;

    const formatPeso = value => `₱${Number(value).toLocaleString('en-PH', { minimumFractionDigits: 2, maximumFractionDigits: 2 })} / L`;

    const updatePreview = () => {
        const raw = deltaInput.value.trim();
        const delta = raw === '' ? 0 : Number(raw);
        if (Number.isFinite(delta)) {
            newCumEl.textContent = formatPeso(currentCumulative + delta);
        }
    };

    deltaInput.addEventListener('input', updatePreview);

    const modalEl = document.getElementById('fuelPriceModal');
    modalEl?.addEventListener('shown.bs.modal', () => {
        deltaInput.focus();
        deltaInput.select();
    });

    form.addEventListener('submit', async event => {
        event.preventDefault();
        if (submitting) return;

        const effectiveDate = dateInput.value.trim();
        const rawDelta = deltaInput.value.trim();
        if (!effectiveDate) {
            ModernAlert.warning('Select an effective date.');
            dateInput.focus();
            return;
        }
        if (rawDelta === '' || Number.isNaN(Number(rawDelta))) {
            ModernAlert.warning('Enter a valid fuel change per liter (0.00 is allowed).');
            deltaInput.focus();
            return;
        }

        const delta = Number(rawDelta);
        if (delta < -500 || delta > 500 || Math.round(delta * 100) !== Math.round(delta * 10000) / 100) {
            ModernAlert.warning('Fuel change must be between -500.00 and +500.00 with at most 2 decimal places.');
            deltaInput.focus();
            return;
        }

        submitting = true;
        submitBtn.disabled = true;
        ModernAlert.showLoading('Preparing rate preview…');

        try {
            const token = form.querySelector('[name="__RequestVerificationToken"]').value;
            const resp = await fetch(form.dataset.createUrl, {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/json',
                    RequestVerificationToken: token
                },
                body: JSON.stringify({
                    effectiveDate,
                    priceChangePerLiter: delta,
                    remarks: remarksInput.value.trim() || null
                })
            });

            if (resp.redirected) {
                throw new Error('Your session may have expired. Sign in again and retry.');
            }
            const data = await resp.json();
            if (!resp.ok || !data.url) {
                throw new Error(data.message || 'Could not prepare weekly fuel review.');
            }

            window.location.assign(data.url);
        } catch (err) {
            ModernAlert.close();
            ModernAlert.error(err.message || 'Could not prepare weekly fuel review.');
        } finally {
            submitting = false;
            submitBtn.disabled = false;
        }
    });
})();
