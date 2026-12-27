// dev-data/parsers — unit tests for the dashboard's pure parser functions.
// Covers the categorize() heuristic, parseBacklog() epic/sub-section
// extraction (with regression coverage for the CRLF + pre-H3 inheritance
// bugs caught during /octo:review), extractDocTitle(), and binActivityByDay().

import { describe, it, expect } from 'vitest';
import {
    categorize,
    parseBacklog,
    extractDocTitle,
    binActivityByDay,
    projectLoopsGoals,
    extractPrRefs,
    extractDocRefs,
    parseValueCatalog,
    classifyQualitySnapshot,
    orderRegressions,
    regressionCause,
    measurementState,
    overdueDays,
    groupRegressions,
    isPinned,
    splitRegressionGroups,
} from './parsers';
import type { MeasurementState, QualityRegression, RegressionCause } from './parsers';

describe('categorize', () => {
    it('returns shipped when title starts with "Shipped"', () => {
        expect(categorize('Shipped (2026-03-28 session)')).toBe('shipped');
        expect(categorize('shipped items')).toBe('shipped');
    });

    it('returns active for Active / In Progress / In-Progress', () => {
        expect(categorize('Active Ideas')).toBe('active');
        expect(categorize('In Progress')).toBe('active');
        expect(categorize('In-Progress Items')).toBe('active');
    });

    it('returns backlog by default', () => {
        expect(categorize('New Ideas')).toBe('backlog');
        expect(categorize('Ear Training & Recognition')).toBe('backlog');
        expect(categorize('')).toBe('backlog');
    });

    it('matches "shipped" after a space boundary inside the title', () => {
        // "Recently shipped" → shipped via the / shipped\b/ branch.
        expect(categorize('Recently shipped')).toBe('shipped');
    });

    it('matches "(shipped" parenthetical marker', () => {
        // Some real BACKLOG.md titles use "Foo (shipped 2026-03-28)".
        expect(categorize('Foo (shipped 2026-03-28)')).toBe('shipped');
    });

    it('is case-insensitive', () => {
        expect(categorize('SHIPPED')).toBe('shipped');
        expect(categorize('ACTIVE')).toBe('active');
    });
});

describe('parseBacklog', () => {
    it('returns zero epics for empty input', () => {
        const p = parseBacklog('');
        expect(p.total_epics).toBe(0);
        expect(p.total_items).toBe(0);
        expect(p.epics).toEqual([]);
    });

    it('parses a single epic with shipped + active + backlog sub-sections', () => {
        const md = [
            '# Project',
            '## My Epic',
            '### Shipped',
            '- one',
            '- two',
            '### Active',
            '- three',
            '### New Ideas',
            '- four',
            '- five',
            '- six',
        ].join('\n');
        const p = parseBacklog(md);
        expect(p.total_epics).toBe(1);
        const epic = p.epics[0];
        expect(epic.title).toBe('My Epic');
        expect(epic.total_items).toBe(6);
        expect(epic.shipped).toBe(2);
        expect(epic.active).toBe(1);
        expect(epic.backlog).toBe(3);
        expect(epic.progress_pct).toBe(33); // 2/6 = 33.33 → 33
        expect(epic.sub_sections).toHaveLength(3);
    });

    it('tolerates CRLF line endings (regression: gatherBacklog initially returned 0)', () => {
        // Same content as above but with Windows line endings.
        const md = [
            '# Project',
            '## My Epic',
            '### Shipped',
            '- one',
            '### New',
            '- two',
        ].join('\r\n');
        const p = parseBacklog(md);
        expect(p.total_epics).toBe(1);
        expect(p.epics[0].title).toBe('My Epic');
        expect(p.epics[0].shipped).toBe(1);
        expect(p.epics[0].backlog).toBe(1);
    });

    it('inherits H2 category for bullets that appear before any H3 (regression: code-reviewer #2)', () => {
        // An epic titled "Shipped Q1" with direct bullets and no H3 should
        // count those bullets as shipped — not silently as backlog.
        const md = [
            '## Shipped Q1',
            '- one',
            '- two',
        ].join('\n');
        const p = parseBacklog(md);
        expect(p.epics[0].shipped).toBe(2);
        expect(p.epics[0].backlog).toBe(0);
        expect(p.epics[0].progress_pct).toBe(100);
    });

    it('rolls untagged H2 bullets into backlog (default category)', () => {
        const md = [
            '## Random Epic',
            '- one',
            '- two',
        ].join('\n');
        const p = parseBacklog(md);
        expect(p.epics[0].shipped).toBe(0);
        expect(p.epics[0].backlog).toBe(2);
        expect(p.epics[0].progress_pct).toBe(0);
    });

    it('counts bullets with - and * markers identically', () => {
        const md = [
            '## Epic',
            '### Items',
            '- a',
            '* b',
            '- c',
        ].join('\n');
        const p = parseBacklog(md);
        expect(p.epics[0].total_items).toBe(3);
    });

    it('ignores bullets that appear before the first H2', () => {
        const md = [
            '- not in any epic',
            '## Real Epic',
            '### Active',
            '- counted',
        ].join('\n');
        const p = parseBacklog(md);
        expect(p.total_items).toBe(1);
        expect(p.epics[0].title).toBe('Real Epic');
    });

    it('aggregates overall_progress_pct across multiple epics', () => {
        const md = [
            '## E1',
            '### Shipped',
            '- a',
            '- b',
            '## E2',
            '### Backlog',
            '- c',
            '- d',
        ].join('\n');
        const p = parseBacklog(md);
        expect(p.total_items).toBe(4);
        expect(p.total_shipped).toBe(2);
        expect(p.overall_progress_pct).toBe(50);
    });

    it('preserves legacy top_sections shape for back-compat', () => {
        const md = '## E1\n### Active\n- a\n## E2\n### Shipped\n- b\n- c';
        const p = parseBacklog(md);
        expect(p.total_sections).toBe(2);
        expect(p.top_sections).toEqual([
            { title: 'E1', item_count: 1 },
            { title: 'E2', item_count: 2 },
        ]);
    });

    it('caps top_sections at 8 epics for the legacy view', () => {
        const epics = Array.from({ length: 12 }, (_, i) => `## Epic ${i}\n### Active\n- item`).join('\n');
        const p = parseBacklog(epics);
        expect(p.total_epics).toBe(12);
        expect(p.top_sections).toHaveLength(8);
    });

    it('captures bullet text on each item', () => {
        const md = [
            '## Epic',
            '### Active',
            '- First bullet body',
            '- Second bullet body',
        ].join('\n');
        const p = parseBacklog(md);
        const items = p.epics[0].sub_sections[0].items;
        expect(items).toHaveLength(2);
        expect(items[0].text).toBe('First bullet body');
        expect(items[1].text).toBe('Second bullet body');
        expect(items[0].status).toBe('active');
        expect(items[0].raw_line).toBe('- First bullet body');
    });

    it('extracts PR refs from bullets', () => {
        const md = [
            '## Epic',
            '### Shipped',
            '- Foo (#313)',
            '- Bar — see PR #207 and #208',
            '- Baz without refs',
        ].join('\n');
        const p = parseBacklog(md);
        const items = p.epics[0].sub_sections[0].items;
        expect(items[0].pr_refs).toEqual([313]);
        expect(items[1].pr_refs).toEqual([207, 208]);
        expect(items[2].pr_refs).toBeUndefined();
    });

    it('extracts doc refs from bullets', () => {
        const md = [
            '## Epic',
            '### Active',
            '- See docs/plans/foo.md for the plan',
            '- Two refs: docs/plans/a.md and [b](docs/plans/b.md)',
            '- No doc here',
        ].join('\n');
        const p = parseBacklog(md);
        const items = p.epics[0].sub_sections[0].items;
        expect(items[0].doc_refs).toEqual(['docs/plans/foo.md']);
        expect(items[1].doc_refs).toEqual(['docs/plans/a.md', 'docs/plans/b.md']);
        expect(items[2].doc_refs).toBeUndefined();
    });

    it('still works for empty epics (no bullets, items: [])', () => {
        const md = [
            '## Empty Epic',
            '## Other',
            '### Shipped',
            '- one',
        ].join('\n');
        const p = parseBacklog(md);
        expect(p.epics[0].title).toBe('Empty Epic');
        expect(p.epics[0].total_items).toBe(0);
        expect(p.epics[0].sub_sections).toHaveLength(0);
        expect(p.epics[1].sub_sections[0].items).toHaveLength(1);
    });

    it('inherits sub-section category on each item', () => {
        const md = [
            '## Epic',
            '### Shipped',
            '- s1',
            '### Active',
            '- a1',
            '### New',
            '- n1',
        ].join('\n');
        const p = parseBacklog(md);
        const subs = p.epics[0].sub_sections;
        expect(subs[0].items[0].status).toBe('shipped');
        expect(subs[1].items[0].status).toBe('active');
        expect(subs[2].items[0].status).toBe('backlog');
    });

    it('item_count and items.length stay in sync', () => {
        const md = [
            '## Epic',
            '### Active',
            '- a',
            '* b',
            '- c (#42)',
        ].join('\n');
        const p = parseBacklog(md);
        const sub = p.epics[0].sub_sections[0];
        expect(sub.item_count).toBe(3);
        expect(sub.items).toHaveLength(3);
    });
});

describe('extractPrRefs', () => {
    it('extracts a single PR ref from parens', () => {
        expect(extractPrRefs('- Foo (#313)')).toEqual([313]);
    });

    it('extracts multiple PR refs', () => {
        expect(extractPrRefs('See #207 and #208')).toEqual([207, 208]);
    });

    it('deduplicates', () => {
        expect(extractPrRefs('#42 and #42 again')).toEqual([42]);
    });

    it('returns empty for no matches', () => {
        expect(extractPrRefs('plain text')).toEqual([]);
    });

    it('ignores in-word matches like foo#1', () => {
        // The non-word boundary requirement should block this.
        expect(extractPrRefs('foo#99')).toEqual([]);
    });

    it('matches at start of line', () => {
        expect(extractPrRefs('#1 first')).toEqual([1]);
    });
});

describe('extractDocRefs', () => {
    it('extracts a bare docs path', () => {
        expect(extractDocRefs('See docs/plans/foo.md')).toEqual(['docs/plans/foo.md']);
    });

    it('extracts a markdown link target', () => {
        expect(extractDocRefs('[plan](docs/plans/foo.md)')).toEqual(['docs/plans/foo.md']);
    });

    it('extracts multiple docs paths', () => {
        const line = 'docs/a.md and docs/b/c.md';
        expect(extractDocRefs(line)).toEqual(['docs/a.md', 'docs/b/c.md']);
    });

    it('deduplicates', () => {
        expect(extractDocRefs('docs/x.md, docs/x.md')).toEqual(['docs/x.md']);
    });

    it('trims trailing punctuation', () => {
        expect(extractDocRefs('See docs/plans/foo.md, please.')).toEqual(['docs/plans/foo.md']);
    });

    it('returns empty for no matches', () => {
        expect(extractDocRefs('plain text with no doc refs')).toEqual([]);
    });
});

describe('extractDocTitle', () => {
    it('prefers the first H1 heading', () => {
        const md = '# The Real Title\n\nSome body text';
        expect(extractDocTitle(md)).toBe('The Real Title');
    });

    it('strips H1 marker whitespace', () => {
        expect(extractDocTitle('#    Spaced Title')).toBe('Spaced Title');
    });

    it('falls back to YAML frontmatter title: when no H1 in first 15 lines', () => {
        const md = '---\ntitle: Frontmatter Title\ndate: 2026-01-01\n---\n\nBody';
        expect(extractDocTitle(md)).toBe('Frontmatter Title');
    });

    it('strips quotes from frontmatter title', () => {
        expect(extractDocTitle('title: "Quoted Title"')).toBe('Quoted Title');
        expect(extractDocTitle("title: 'Single Quoted'")).toBe('Single Quoted');
    });

    it('returns null when neither H1 nor title: is present', () => {
        expect(extractDocTitle('Just some prose without a heading.')).toBeNull();
    });

    it('tolerates CRLF', () => {
        expect(extractDocTitle('# Heading\r\nBody')).toBe('Heading');
    });

    it('only scans the first 15 lines', () => {
        const md = Array.from({ length: 20 }, () => 'filler line').join('\n') + '\n# Late Heading';
        expect(extractDocTitle(md)).toBeNull();
    });
});

describe('binActivityByDay', () => {
    const fixedNow = new Date('2026-05-23T00:00:00Z');

    it('returns an entry for every day in the window', () => {
        const bins = binActivityByDay([], 7, fixedNow);
        expect(bins).toHaveLength(7);
        // First entry should be 6 days ago, last entry should be today.
        expect(bins[0].date).toBe('2026-05-17');
        expect(bins[bins.length - 1].date).toBe('2026-05-23');
    });

    it('zero-fills days with no activity', () => {
        const bins = binActivityByDay(['2026-05-22T10:00:00Z'], 7, fixedNow);
        const map = Object.fromEntries(bins.map((b) => [b.date, b.count]));
        expect(map['2026-05-22']).toBe(1);
        expect(map['2026-05-21']).toBe(0);
        expect(map['2026-05-20']).toBe(0);
    });

    it('counts multiple commits on the same day', () => {
        const ts = ['2026-05-23T01:00:00Z', '2026-05-23T05:00:00Z', '2026-05-23T23:59:59Z'];
        const bins = binActivityByDay(ts, 7, fixedNow);
        const today = bins.find((b) => b.date === '2026-05-23');
        expect(today?.count).toBe(3);
    });

    it('drops timestamps outside the window', () => {
        const ts = ['2025-01-01T00:00:00Z', '2026-05-23T12:00:00Z'];
        const bins = binActivityByDay(ts, 7, fixedNow);
        const total = bins.reduce((s, b) => s + b.count, 0);
        expect(total).toBe(1);
    });

    it('ignores empty / null timestamp strings safely', () => {
        const bins = binActivityByDay(['', '2026-05-23T00:00:00Z'], 7, fixedNow);
        const total = bins.reduce((s, b) => s + b.count, 0);
        expect(total).toBe(1);
    });
});

describe('projectLoopsGoals', () => {
    const now = new Date('2026-05-24T12:00:00Z');

    it('returns empty buckets for no lines', () => {
        const p = projectLoopsGoals([], now);
        expect(p.active_loops).toEqual([]);
        expect(p.active_goals).toEqual([]);
        expect(p.completed_recent).toEqual([]);
        expect(p.total_records).toBe(0);
    });

    it('skips blank lines + malformed JSON without throwing', () => {
        const lines = [
            '',
            '   ',
            '{not valid json',
            '{"id":"x"}',                              // missing kind+status — drop
            '{"id":"y","kind":"loop","status":"active","started_at":"2026-05-24T10:00:00Z","last_activity_at":"2026-05-24T10:00:00Z","session_id":"s1","prompt_or_condition":"keep","turn_count":0}',
        ];
        const p = projectLoopsGoals(lines, now);
        expect(p.active_loops.length).toBe(1);
        expect(p.active_loops[0].id).toBe('y');
    });

    it('latest-line-per-id wins (turn event supersedes start event)', () => {
        const start = '{"id":"a1","kind":"loop","status":"active","started_at":"2026-05-24T10:00:00Z","last_activity_at":"2026-05-24T10:00:00Z","session_id":"s1","prompt_or_condition":"test","turn_count":0}';
        const turn  = '{"id":"a1","kind":"loop","status":"active","started_at":"2026-05-24T10:00:00Z","last_activity_at":"2026-05-24T11:30:00Z","session_id":"s1","prompt_or_condition":"test","turn_count":3}';
        const p = projectLoopsGoals([start, turn], now);
        expect(p.active_loops.length).toBe(1);
        expect(p.active_loops[0].turn_count).toBe(3);
        expect(p.active_loops[0].last_activity_at).toBe('2026-05-24T11:30:00Z');
    });

    it('separates loops from goals', () => {
        const loop = '{"id":"L1","kind":"loop","status":"active","started_at":"2026-05-24T10:00:00Z","last_activity_at":"2026-05-24T11:00:00Z","session_id":"s","prompt_or_condition":"x","turn_count":1}';
        const goal = '{"id":"G1","kind":"goal","status":"active","started_at":"2026-05-24T10:00:00Z","last_activity_at":"2026-05-24T11:00:00Z","session_id":"s","prompt_or_condition":"y","turn_count":1}';
        const p = projectLoopsGoals([loop, goal], now);
        expect(p.active_loops.map((r) => r.id)).toEqual(['L1']);
        expect(p.active_goals.map((r) => r.id)).toEqual(['G1']);
    });

    it('drops archived records, surfaces completed ones < cutoff', () => {
        const archived = '{"id":"old","kind":"loop","status":"archived","started_at":"2026-05-01T00:00:00Z","last_activity_at":"2026-05-01T00:00:00Z","session_id":"s","prompt_or_condition":"old","turn_count":99}';
        const completedRecent = '{"id":"done","kind":"goal","status":"completed","started_at":"2026-05-23T00:00:00Z","last_activity_at":"2026-05-23T12:00:00Z","session_id":"s","prompt_or_condition":"finished","turn_count":5}';
        const completedStale  = '{"id":"stale","kind":"goal","status":"completed","started_at":"2026-05-10T00:00:00Z","last_activity_at":"2026-05-10T00:00:00Z","session_id":"s","prompt_or_condition":"forgotten","turn_count":12}';
        const p = projectLoopsGoals([archived, completedRecent, completedStale], now, 7);
        expect(p.active_loops).toEqual([]);
        expect(p.active_goals).toEqual([]);
        expect(p.completed_recent.map((r) => r.id)).toEqual(['done']);
    });

    it('decorates active rows with age + last_activity_min_ago', () => {
        const rec = '{"id":"d1","kind":"loop","status":"active","started_at":"2026-05-24T10:00:00Z","last_activity_at":"2026-05-24T11:45:00Z","session_id":"s","prompt_or_condition":"hi","turn_count":2}';
        const p = projectLoopsGoals([rec], now);
        expect(p.active_loops[0].age_min).toBe(120);
        expect(p.active_loops[0].last_activity_min_ago).toBe(15);
    });

    it('sorts active rows newest-activity-first', () => {
        const a = '{"id":"A","kind":"loop","status":"active","started_at":"2026-05-24T08:00:00Z","last_activity_at":"2026-05-24T08:30:00Z","session_id":"s","prompt_or_condition":"a","turn_count":0}';
        const b = '{"id":"B","kind":"loop","status":"active","started_at":"2026-05-24T09:00:00Z","last_activity_at":"2026-05-24T11:00:00Z","session_id":"s","prompt_or_condition":"b","turn_count":0}';
        const c = '{"id":"C","kind":"loop","status":"active","started_at":"2026-05-24T07:00:00Z","last_activity_at":"2026-05-24T10:00:00Z","session_id":"s","prompt_or_condition":"c","turn_count":0}';
        const p = projectLoopsGoals([a, b, c], now);
        expect(p.active_loops.map((r) => r.id)).toEqual(['B', 'C', 'A']);
    });

    it('paused records appear in the active bucket (operator action queued)', () => {
        const paused = '{"id":"p1","kind":"goal","status":"paused","started_at":"2026-05-24T10:00:00Z","last_activity_at":"2026-05-24T11:00:00Z","session_id":"s","prompt_or_condition":"hold","turn_count":4}';
        const p = projectLoopsGoals([paused], now);
        expect(p.active_goals.length).toBe(1);
        expect(p.active_goals[0].status).toBe('paused');
    });
});

describe('parseValueCatalog', () => {
    const sample = [
        '{"schema_version":"0.1.0","id":"crate/ix-agent","repo":"ix","kind":"demo","title":"ix-agent","reach":4,"impact":4,"confidence":3,"stars":4,"score01":0.7268,"rationale":"r"}',
        '{"schema_version":"0.1.0","id":"ix","repo":"ix","kind":"repo","title":"ix","reach":4,"impact":5,"confidence":3,"stars":4,"score01":0.78}',
    ].join('\n');

    it('parses one record per non-empty line', () => {
        const recs = parseValueCatalog(sample);
        expect(recs).toHaveLength(2);
        expect(recs[0].id).toBe('crate/ix-agent');
        expect(recs[0].stars).toBe(4);
        expect(recs[1].kind).toBe('repo');
    });

    it('ignores blank lines and trailing newline', () => {
        expect(parseValueCatalog(`\n${sample}\n\n`)).toHaveLength(2);
    });

    it('skips malformed lines without throwing (one bad line ≠ blank scorecard)', () => {
        const withGarbage = `${sample}\n{ this is not json\n{"id":"x"}`; // last is valid JSON but missing kind/stars
        const recs = parseValueCatalog(withGarbage);
        expect(recs).toHaveLength(2); // the two good records survive
        expect(recs.every((r) => typeof r.stars === 'number')).toBe(true);
    });

    it('returns empty array for empty input', () => {
        expect(parseValueCatalog('')).toEqual([]);
    });
});

describe('classifyQualitySnapshot', () => {
    const NOW = new Date('2026-08-09T12:00:00Z');
    const FRESH = '2026-08-09T00:00:00Z';   // 0.5 days before NOW
    const OLD = '2026-07-20T12:00:00Z';     // 20 days before NOW

    // Rule 0 — no adverse signal. Preserves the pre-change behaviour exactly:
    // a snapshot the scorecard never reported must not start appearing.
    it('returns ok when the snapshot carries no oracle_status', () => {
        expect(classifyQualitySnapshot('chatbot-qa', { emitted_at: FRESH }, NOW).kind).toBe('ok');
    });

    it('returns ok when oracle_status is ok, however old the snapshot is', () => {
        const v = classifyQualitySnapshot('invariants', { emitted_at: OLD, oracle_status: 'ok' }, NOW);
        expect(v.kind).toBe('ok');
    });

    // Rule A — advisory.
    it('classifies a fresh advisory snapshot as advisory, never a regression', () => {
        const v = classifyQualitySnapshot('maintain-gate', { emitted_at: FRESH, oracle_status: 'warn', advisory: true }, NOW);
        expect(v.kind).toBe('advisory');
    });

    it('demotes an advisory snapshot regardless of its age', () => {
        const v = classifyQualitySnapshot('maintain-gate', { emitted_at: OLD, oracle_status: 'warn', advisory: true }, NOW);
        expect(v.kind).toBe('advisory');
    });

    it('reads advisory dynamically — advisory:false is not exempt', () => {
        // ga#428 flips maintain-gate to advisory:false at IX Phase-3b; the
        // classifier must follow the field, not assume it stays true.
        const v = classifyQualitySnapshot('maintain-gate', { emitted_at: FRESH, oracle_status: 'warn', advisory: false }, NOW);
        expect(v.kind).toBe('regression');
    });

    // Rule B — binding non-ok verdict.
    it('classifies a binding, non-ok snapshot as a regression', () => {
        expect(classifyQualitySnapshot('embeddings', { emitted_at: FRESH, oracle_status: 'warn' }, NOW).kind).toBe('regression');
        expect(classifyQualitySnapshot('readme-drift', { emitted_at: FRESH, oracle_status: 'error' }, NOW).kind).toBe('regression');
    });

    // Age must never demote. An earlier draft demoted anything older than a
    // fixed 7 days; 7 days is exactly readme-drift's weekly producer cadence,
    // so that rule silently moved a genuine red verdict out of regressions[]
    // ~20h after it shipped. Classification is now a pure function of the
    // snapshot's own fields — age is reported, never acted on.
    it('never demotes a binding non-ok snapshot on age alone, however old', () => {
        const snap = { emitted_at: OLD, oracle_status: 'error' };
        expect(classifyQualitySnapshot('readme-drift', snap, NOW).kind).toBe('regression');
        for (const later of ['2026-09-15T12:00:00Z', '2027-01-01T12:00:00Z', '2030-01-01T12:00:00Z']) {
            expect(classifyQualitySnapshot('readme-drift', snap, new Date(later)).kind).toBe('regression');
        }
    });

    it('keeps a non-ok snapshot with absent or unparseable emitted_at a regression', () => {
        // Unknown freshness must fail TOWARD reporting on this surface: a
        // binding bad verdict may not vanish because its timestamp is missing.
        expect(classifyQualitySnapshot('x', { oracle_status: 'warn' }, NOW).kind).toBe('regression');
        expect(classifyQualitySnapshot('x', { emitted_at: 'not-a-date', oracle_status: 'warn' }, NOW).kind).toBe('regression');
    });

    // Label + age. The label is a PUBLISHED string with four rendering
    // consumers — it must stay byte-identical to the pre-change one.
    it('keeps the published label identical to the pre-change string', () => {
        const v = classifyQualitySnapshot('maintain-gate', { emitted_at: OLD, oracle_status: 'warn', advisory: true }, NOW);
        expect(v.label).toBe('maintain-gate: oracle_status=warn');
    });

    it('reports ageDays from emitted_at, and null when it is unknown', () => {
        expect(classifyQualitySnapshot('x', { emitted_at: OLD, oracle_status: 'warn' }, NOW).ageDays).toBeCloseTo(20, 5);
        expect(classifyQualitySnapshot('x', { oracle_status: 'warn' }, NOW).ageDays).toBeNull();
    });

    it('tolerates a non-object payload without throwing', () => {
        expect(classifyQualitySnapshot('x', null, NOW).kind).toBe('ok');
        expect(classifyQualitySnapshot('x', 'garbage', NOW).kind).toBe('ok');
    });
});

describe('orderRegressions', () => {
    const entry = (domain: string, cause: RegressionCause, ageDays: number | null = 1) =>
        ({ domain, cause, measurement: 'measured' as const, ageDays, label: domain });
    const order = (...entries: QualityRegression[]) => orderRegressions(entries).map((e) => e.domain);

    it('puts errors first, then unreadable, warnings and drops, whatever their age', () => {
        expect(order(entry('d', 'drop', 0), entry('w', 'warn', 1), entry('u', 'unreadable', 2), entry('e', 'error', 90)))
            .toEqual(['e', 'u', 'w', 'd']);
    });

    it('within one cause, puts the newest first and undated entries last', () => {
        expect(order(entry('undated', 'warn', null), entry('old', 'warn', 9), entry('new', 'warn', 0)))
            .toEqual(['new', 'old', 'undated']);
    });

    it('falls back to the domain name, undated entries included', () => {
        expect(order(entry('b', 'error'), entry('a', 'error'))).toEqual(['a', 'b']);
        expect(order(entry('b', 'error', null), entry('a', 'error', null))).toEqual(['a', 'b']);
    });

    it('leaves its input alone', () => {
        const input = [entry('w', 'warn'), entry('e', 'error')];
        orderRegressions(input);
        expect(input.map((e) => e.domain)).toEqual(['w', 'e']);
    });

    it('ranks an oracle_status outside the contract as an error', () => {
        expect(regressionCause('warn')).toBe('warn');
        expect(regressionCause('error')).toBe('error');
        expect(regressionCause('fail')).toBe('error');
    });
});

describe('regression groups', () => {
    const CAUSES: RegressionCause[] = ['error', 'unreadable', 'warn', 'drop'];
    const STATES: MeasurementState[] = ['measured', 'outage', 'not_measured'];
    const entry = (domain: string, cause: RegressionCause, measurement: MeasurementState = 'measured', ageDays: number | null = 1) =>
        ({ domain, cause, measurement, ageDays, label: `${domain}/${cause}` });

    it('tells an outage, an unmeasured run and a wrong chatbot apart', () => {
        for (const reason of ['backend_unavailable', 'runner_incomplete']) {
            expect(measurementState({ oracle_status: 'warn', degraded: true, degraded_reason: reason })).toBe('outage');
        }
        for (const reason of ['environment_incomplete', 'index_absent_on_runner', undefined]) {
            expect(measurementState({ oracle_status: 'warn', degraded: true, degraded_reason: reason })).toBe('not_measured');
        }
        expect(measurementState({ oracle_status: 'error', degraded: false })).toBe('measured');
        expect(measurementState(null)).toBe('measured');
    });

    it('keeps one group per domain, with its exact count and most urgent cause', () => {
        const groups = groupRegressions([entry('a', 'drop'), entry('b', 'warn'), entry('a', 'error')]);
        expect(groups.map((g) => [g.domain, g.cause, g.count])).toEqual([['a', 'error', 2], ['b', 'warn', 1]]);
        expect(groups[0].labels).toEqual(['a/error', 'a/drop']);
    });

    it('shows a chatbot outage even when it ranks third', () => {
        const { visible, hidden } = splitRegressionGroups(groupRegressions([
            entry('embeddings', 'warn', 'not_measured', 0), entry('chatbot-qa', 'warn', 'outage', 0.3),
            entry('theory-qa', 'warn', 'measured', 84), entry('readme-drift', 'error', 'measured', 5),
        ]));
        expect(visible.map((g) => g.domain)).toEqual(['readme-drift', 'chatbot-qa']);
        expect(hidden.map((g) => g.domain)).toEqual(['embeddings', 'theory-qa']);
    });

    it('fills the free rows in order when little is pinned', () => {
        const groups = groupRegressions([entry('a', 'warn'), entry('b', 'warn'), entry('c', 'warn')]);
        expect(splitRegressionGroups(groups).visible.map((g) => g.domain)).toEqual(['a', 'b']);
        expect(splitRegressionGroups([]).hidden).toEqual([]);
    });

    // Every multiset of up to four entries over three domains, four causes and three states.
    it('loses, repeats and folds nothing it should not, for every small input', () => {
        const pool = ['a', 'b', 'c'].flatMap((d) => CAUSES.flatMap((c) => STATES.map((m) => entry(d, c, m))));
        const errors: string[] = [];
        const check = (input: QualityRegression[]) => {
            const groups = groupRegressions(input);
            const { visible, hidden } = splitRegressionGroups(groups);
            const shown = [...visible, ...hidden];
            const labels = shown.flatMap((g) => g.labels).sort().join();
            const ranks = groups.map((g) => CAUSES.indexOf(g.cause));
            const ok = labels === input.map((r) => r.label).sort().join()
                && new Set(shown.map((g) => g.domain)).size === shown.length
                && shown.every((g) => g.count === input.filter((r) => r.domain === g.domain).length && g.count === g.labels.length)
                && ranks.every((rank, i) => i === 0 || ranks[i - 1] <= rank)
                && !hidden.some(isPinned)
                && input.filter(isPinned).every((r) => visible.some((g) => g.domain === r.domain));
            if (!ok) errors.push(JSON.stringify(input));
        };
        const walk = (from: number, picked: QualityRegression[]) => {
            check(picked);
            if (picked.length === 4) return;
            for (let i = from; i < pool.length; i += 1) walk(i, [...picked, pool[i]]);
        };
        walk(0, []);
        expect(errors.slice(0, 3)).toEqual([]);
    });
});

describe('overdueDays', () => {
    const NOW = new Date('2026-12-26T12:00:00Z');
    const at = (hoursAgo: number, every?: unknown) =>
        ({ emitted_at: new Date(NOW.getTime() - hoursAgo * 3_600_000).toISOString(), expected_every_hours: every });

    it('stays quiet through a late run and speaks once a daily snapshot is missed', () => {
        expect(overdueDays(at(35, 24), NOW)).toBeNull();
        expect(overdueDays(at(37, 24), NOW)).toBe(1);
        expect(overdueDays(at(26 * 24, 24), NOW)).toBe(26);
    });

    it('follows the cadence that the producer declares', () => {
        expect(overdueDays(at(9 * 24, 168), NOW)).toBeNull();
        expect(overdueDays(at(11 * 24, 168), NOW)).toBe(11);
    });

    it('never judges a producer that declares no usable cadence or date', () => {
        for (const every of [undefined, null, 0, -1, '24', Number.NaN]) expect(overdueDays(at(9999, every), NOW)).toBeNull();
        expect(overdueDays({ expected_every_hours: 24 }, NOW)).toBeNull();
        expect(overdueDays(null, NOW)).toBeNull();
    });
});
