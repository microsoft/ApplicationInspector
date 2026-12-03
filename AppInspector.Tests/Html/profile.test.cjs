// Copyright (C) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE.txt in the project root for license information.
// Run with: node --test AppInspector.Tests/Html/profile.test.cjs

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

const script = fs.readFileSync(path.join(__dirname,
    '../../AppInspector.CLI/html/resources/js/appinspector.js'), 'utf8');

// Only the jQuery operations used by the profile page are needed. Execute the
// shipped script, rather than copying the tag-selection logic into the tests.
function profile(metadata, targets) {
    const icons = targets.map(target => ({ data: { target }, classes: new Set(), handlers: {}, children: [] }));
    const tbody = { data: {}, classes: new Set(), handlers: {}, children: [] };
    const document = {};

    function collection(elements) {
        return {
            ready() { return this; },
            each(callback) { elements.forEach((element, index) => callback.call(element, index, element)); return this; },
            data(key, value) {
                if (value === undefined) return elements[0]?.data[key];
                elements.forEach(element => element.data[key] = value);
                return this;
            },
            attr() { return this; },
            addClass(name) { elements.forEach(element => element.classes.add(name)); return this; },
            closest() { return this; },
            click() { return this; },
            on(event, ...args) {
                elements.forEach(element => element.handlers[event] = args.at(-1));
                return this;
            },
            empty() { elements.forEach(element => element.children = []); return this; },
            append(child) { elements.forEach(element => element.children.push(child)); return this; },
            text(value) { elements.forEach(element => element.text = value); return this; },
            elements
        };
    }

    function $(selector) {
        if (selector === 'a.feature_icon') return collection(icons);
        if (selector === '#features table tbody') return collection([tbody]);
        if (typeof selector === 'object') return collection([selector]);
        if (selector.startsWith('<')) return collection([{ data: {}, classes: new Set(), handlers: {}, children: [] }]);
        return collection([]);
    }

    const context = vm.createContext({ $, document, data: { MetaData: metadata } });
    vm.runInContext(script + '\nnew TemplateInsertion(data).processProfilePage();', context);
    return {
        disabled: icons.map(icon => icon.classes.has('disabled')),
        click(index) { icons[index].handlers.click({ target: icons[index] }); },
        rows: tbody
    };
}

function metadata(tags, detailed = false) {
    return {
        uniqueTags: tags,
        detailedMatchList: detailed ? tags.map(tag => ({ tags: [tag], ruleName: tag + ' rule', confidence: 'High' })) : []
    };
}

test('tags-only reports activate both icons for a detected feature', () => {
    const result = profile(metadata(['Cryptography.Cipher.AES']), ['Cryptography.Cipher', 'Cryptography.Cipher', 'Authentication']);
    assert.deepEqual(result.disabled, [false, false, true]);
});

test('full reports retain the same detected and absent feature states', () => {
    const result = profile(metadata(['Cryptography.Cipher.AES'], true), ['Cryptography.Cipher', 'Authentication']);
    assert.deepEqual(result.disabled, [false, true]);
});

test('full reports retain features recorded alongside metric tags', () => {
    // MetaDataHelper omits a mixed metric/feature tag set from uniqueTags but
    // keeps the detailed match when it contains a non-counter tag.
    const result = profile({
        uniqueTags: [],
        detailedMatchList: [{ tags: ['Cryptography.Cipher.AES', 'Test.Metric.Count'] }]
    }, ['Cryptography.Cipher']);
    assert.deepEqual(result.disabled, [false]);
});

test('tags-only detection preserves case-insensitive regular expressions', () => {
    const result = profile(metadata(['Cryptography.Cipher.AES', 'Data.SQL']), ['^cryptography\\.cipher\\.', '^data\\.(sql|xml)$', '^Cipher$']);
    assert.deepEqual(result.disabled, [false, false, true]);
});

test('tags-only detection checks later tags as well as the first', () => {
    const result = profile(metadata(['Unrelated.Feature', 'Cryptography.Cipher.AES']), ['Cryptography']);
    assert.deepEqual(result.disabled, [false]);
});

test('a report with no detections keeps every feature disabled', () => {
    const result = profile(metadata([]), ['Cryptography', 'Authentication']);
    assert.deepEqual(result.disabled, [true, true]);
});

test('icons without target patterns remain disabled', () => {
    const result = profile(metadata(['Cryptography']), ['', undefined]);
    assert.deepEqual(result.disabled, [true, true]);
});

test('full-report feature clicks still populate associated rules', () => {
    const result = profile(metadata(['Cryptography.Cipher.AES'], true), ['Cryptography']);
    result.click(0);
    const row = result.rows.children[0].elements[0];
    const cell = row.children[0].elements[0];
    const link = cell.children[0].elements[0];
    assert.equal(link.text, 'Cryptography.Cipher.AES rule');
    assert.equal(link.data.ruleId, 'Cryptography.Cipher.AES rule');
});
