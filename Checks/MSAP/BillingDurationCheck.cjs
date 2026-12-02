const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');

const source = fs.readFileSync(path.resolve(__dirname, '../../IBSWeb/wwwroot/msap/js/billing-preparation.js'), 'utf8');
const calculation = source.slice(source.indexOf('    function roundMoney('), source.indexOf('    function renderServices('));
let skipped = false;
let discount = 10;
const context = vm.createContext({
    commercialEnabled: true,
    $: selector => ({ is: () => selector === '#SkipCosDiscount' ? skipped : true, val: () => discount })
});
vm.runInContext(calculation, context);

function charges() {
    return vm.runInContext('charges(ticket)', context);
}

// IBS-164: 2-decimal duration takes precedence over 4-decimal actualHours
context.ticket = {
    dispatchRate: 100,
    bafRate: 50,
    duration: 2.03,
    actualHours: 2.0333,
    dispatchChargeType: 'Per hour',
    bafChargeType: 'Per hour'
};
assert.equal(charges().basicGross, 203, 'Per-hour Basic must use 2-decimal duration (2.03), not 4-decimal actualHours (2.0333).');
assert.equal(charges().bafGross, 101.5, 'Per-hour BAF must use 2-decimal duration (2.03).');
assert.equal(charges().basic, 182.7, 'Discounted Basic must compute from 2-decimal duration.');
assert.equal(charges().baf, 91.35, 'Discounted BAF must compute from 2-decimal duration.');

// Synthetic fallback when duration is omitted
context.ticket = {
    dispatchRate: 100,
    bafRate: 20,
    actualHours: 1.25,
    dispatchChargeType: 'Per hour',
    bafChargeType: 'Per move'
};
skipped = true;
assert.equal(charges().basicGross, 125, 'Fallback to actualHours when duration is omitted must still work.');

// 1-hour minimum enforcement
context.ticket = {
    dispatchRate: 100,
    bafRate: 50,
    duration: 0.5,
    actualHours: 0.5,
    dispatchChargeType: 'Per hour',
    bafChargeType: 'Per hour'
};
assert.equal(charges().basicGross, 100, 'Duration below 1.00 must enforce 1-hour minimum.');
assert.equal(charges().bafGross, 50, 'BAF per-hour below 1.00 must enforce 1-hour minimum.');

// Waived BAF minimum hours (e.g., Petrotrade @ Chevron: 0.33h BAF with flat Per move Basic)
context.ticket = {
    dispatchRate: 37000,
    bafRate: 12817,
    duration: 0.33,
    actualHours: 0.3333,
    dispatchChargeType: 'Per move',
    bafChargeType: 'Per hour',
    waiveBafMinimumHours: true
};
assert.equal(charges().basicGross, 37000, 'Per-move Basic must stay flat when BAF minimum is waived.');
assert.equal(charges().bafGross, 4229.61, 'Waived BAF minimum must use exact 2-decimal fractional hours (0.33 x 12817 = 4229.61).');

console.log('PASS: IBS-164 billing-preparation.js 2-decimal duration precedence, fallback, 1-hour minimum, and waived BAF minimum verified.');
