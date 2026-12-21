// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// The genre rewrite button reports the server's counts as one line. Pin that line, since it is
// all the user sees of a dry run before deciding to write.

'use strict';

const test = require('node:test');
const assert = require('node:assert');
const { loadConfig } = require('./helpers/config-harness');

test('dry run summary says what would change and lists skip reasons', () => {
    const config = loadConfig();
    const line = config.genreRewriteSummary({
        DryRun: true,
        Scanned: 10,
        Changed: 4,
        Unchanged: 5,
        Skipped: { SkippedNotOurs: 1 },
    });
    assert.strictEqual(line, 'Dry run: scanned 10, would change 4, unchanged 5, skipped (NotOurs) 1.');
});

test('a real run that stopped at the limit says so', () => {
    const config = loadConfig();
    const line = config.genreRewriteSummary({
        DryRun: false,
        Scanned: 1,
        Changed: 1,
        Unchanged: 0,
        Skipped: {},
        StoppedAtLimit: true,
    });
    assert.strictEqual(line, 'scanned 1, changed 1, unchanged 0, stopped at the limit.');
});

test('the limit field accepts only whole numbers, never falling back to no limit', () => {
    const config = loadConfig();
    assert.strictEqual(config.parseGenreRewriteLimit('1'), 1);
    assert.strictEqual(config.parseGenreRewriteLimit(' 0 '), 0);
    for (const bad of ['', '-1', '0.5', '1e3', 'abc', null, undefined]) {
        assert.strictEqual(config.parseGenreRewriteLimit(bad), null, `"${bad}" should be refused`);
    }
});

test('folders that were not walked are reported', () => {
    const config = loadConfig();
    const line = config.genreRewriteSummary({ DryRun: true, Scanned: 0, Changed: 0, Unchanged: 0, Skipped: {}, FolderProblems: { Missing: 1 } });
    assert.strictEqual(line, 'Dry run: scanned 0, would change 0, unchanged 0, folders not walked (Missing) 1.');
});
