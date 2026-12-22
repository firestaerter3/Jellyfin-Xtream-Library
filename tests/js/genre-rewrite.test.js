// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// The genre rewrite button reports the server's counts as one line. Pin that line, since it is
// all the user sees of a dry run before deciding to write.

'use strict';

const test = require('node:test');
const assert = require('node:assert');
const { loadConfig, element, withDocument } = require('./helpers/config-harness');

test('dry run summary says what would change and lists skip reasons', () => {
    const config = loadConfig();
    const line = config.genreRewriteSummary({
        DryRun: true,
        Scanned: 10,
        Changed: 4,
        Unchanged: 5,
        Skipped: { SkippedNotOurs: 1 },
    });
    assert.strictEqual(line, 'NFO files: Dry run: scanned 10, would change 4, unchanged 5, skipped (NotOurs) 1. Items in Jellyfin: would change 0.');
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
    assert.strictEqual(line, 'NFO files: scanned 1, changed 1, unchanged 0, stopped at the limit. Items in Jellyfin: changed 0.');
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
    assert.strictEqual(line, 'NFO files: Dry run: scanned 0, would change 0, unchanged 0, folders not walked (Missing) 1. Items in Jellyfin: would change 0.');
});

test('items in Jellyfin are reported: changed, other versions, left alone and failed', () => {
    const config = loadConfig();
    const line = config.genreRewriteSummary({
        Scanned: 9, Changed: 8, Unchanged: 1, Skipped: {}, StoppedForScan: true,
        ItemsChanged: 5, VersionsChanged: 2, VersionsLeft: 1, ItemFailures: 3,
        ItemsLeft: { OtherGenres: 1, SomethingNew: 4 },
    });
    assert.strictEqual(line, 'NFO files: scanned 9, changed 8, unchanged 1, stopped because a library scan started. '
        + 'Items in Jellyfin: changed 5, changed 2 other movie version(s), left alone (has other genres, maybe edited by hand) 1, '
        + 'left alone (SomethingNew) 4, left alone (other movie versions: locked, other genres, or an NFO that is newer or whose date cannot be read) 1, FAILED 3.');
});

test('items for which nothing had to change are reported apart from the items left alone', () => {
    const config = loadConfig();
    const data = {
        Scanned: 7, Changed: 0, Unchanged: 7, Skipped: {}, ItemsLeft: { OtherGenres: 1 },
        ItemsNoChangeNeeded: { WebImage: 1, AlreadyRight: 3, Locked: 1, SomethingNew: 1 },
    };
    assert.strictEqual(config.genreRewriteSummary(data), 'NFO files: scanned 7, changed 0, unchanged 7. '
        + 'Items in Jellyfin: changed 0, left alone (has other genres, maybe edited by hand) 1, '
        + 'no change needed (already has the genres) 3, no change needed (locked in Jellyfin) 1, '
        + 'no change needed (SomethingNew) 1, no change needed (Jellyfin has not stored an image of it yet) 1.');
    assert.match(config.genreRewriteHtml(data), /color: green/);
});

test('a failure is never shown as a success', () => {
    const config = loadConfig();
    const failedItem = config.genreRewriteHtml({ Changed: 5, ItemsChanged: 5, ItemFailures: 1, FailedFiles: ['Movies/<A>.nfo'] });
    assert.match(failedItem, /color: red/);
    assert.doesNotMatch(failedItem, /color: green/);
    assert.match(failedItem, /Not everything worked/);
    assert.match(failedItem, /Failed in Jellyfin:<br>Movies\/&lt;A&gt;\.nfo/);
    assert.match(config.genreRewriteHtml({ Changed: 5, Skipped: { SkippedIoError: 1 } }), /color: red/);

    assert.match(config.genreRewriteHtml({ FolderProblems: { Unreadable: 1 } }), /color: red/);

    const missing = config.genreRewriteHtml({ Scanned: 0, FolderProblems: { Missing: 2 } });
    assert.match(missing, /color: orange/);
    assert.match(missing, /Not all library folders were looked at/);
    assert.doesNotMatch(missing, /color: green/);

    const good = config.genreRewriteHtml({ Changed: 1, ItemsChanged: 1, Skipped: { SkippedNotOurs: 1 }, ChangedFiles: ['Movies/A.nfo'] });
    assert.match(good, /color: green/);
    assert.doesNotMatch(good, /color: red/);
});

test('items left with other genres are listed by name', () => {
    const config = loadConfig();
    const html = config.genreRewriteHtml({ DryRun: true, ItemsLeft: { OtherGenres: 1 }, OtherGenresFiles: ['Movies/A.nfo'] });
    assert.match(html, /edit them in Jellyfin:<br>Movies\/A\.nfo/);
});

test('items left because of an image that is not stored yet are orange, with their own reason', () => {
    const config = loadConfig();
    const html = config.genreRewriteHtml({ Changed: 3, ItemsChanged: 3, Skipped: { SkippedWebImage: 2 }, ItemsLeft: { WebImage: 2 } });
    assert.match(html, /color: orange/);
    assert.doesNotMatch(html, /color: (green|red)/);
    assert.match(html, /Some items were left alone with their NFO/);
    assert.match(html, /left alone \(Jellyfin has not stored an image of it yet\) 2/);
    assert.match(config.genreRewriteHtml({ ItemFailures: 1, ItemsLeft: { WebImage: 1 } }), /color: red/);
});

test('the question before a real run says what the limit counts', () => {
    const config = loadConfig();
    const ask = (limit) => {
        const restore = withDocument({
            genreRewriteStatus: element(),
            chkGenreRewriteDryRun: element({ checked: false }),
            txtGenreRewriteLimit: element({ value: limit }),
            selGenreRewriteScope: element({ value: 'All' }),
        });
        const previous = global.window;
        let question = null;
        global.window = { confirm: (text) => { question = text; return false; } };
        try {
            config.rewriteGenres();
        } finally {
            restore();
            if (previous === undefined) { delete global.window; } else { global.window = previous; }
        }
        return question;
    };
    assert.match(ask('5'), /There is no undo\. At most 5 movies and series are changed\.$/);
    assert.match(ask('1'), /At most 1 movie or series is changed\.$/);
    assert.match(ask('0'), /There is no undo\.$/);
});
