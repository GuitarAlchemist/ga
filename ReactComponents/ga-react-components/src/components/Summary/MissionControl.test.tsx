// MissionControl — the quality rows of "At risk", rendered from a manifest.
// The grouping rules are covered in dev-data/parsers.test.ts; this checks what reaches the screen.

import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, within } from '@testing-library/react';
import { MissionControl } from './MissionControl';
import { groupRegressions } from '../../dev-data/parsers';
import type { MeasurementState, QualityRegression, RegressionCause } from '../../dev-data/parsers';

const entry = (domain: string, cause: RegressionCause, measurement: MeasurementState, ageDays: number): QualityRegression =>
    ({ domain, cause, measurement, ageDays, label: `${domain}: ${cause}` });

const OTHERS = [
    entry('embeddings', 'warn', 'not_measured', 0),
    entry('readme-drift', 'error', 'measured', 5),
    entry('theory-qa', 'warn', 'measured', 84),
];

async function atRiskText(chatbot?: QualityRegression): Promise<string> {
    const regressions = chatbot ? [chatbot, ...OTHERS] : [];
    vi.stubGlobal('fetch', vi.fn(async (url: string) => url.endsWith('/manifest')
        ? { ok: true, json: async () => ({ quality: { domains: {}, regression_groups: groupRegressions(regressions) } }) }
        : { ok: false, status: 404, json: async () => ({}) }));
    render(<MissionControl />);
    const quadrant = await screen.findByTestId('quadrant-at-risk');
    if (chatbot) await within(quadrant).findByText('+2 more');
    return quadrant.textContent ?? '';
}

describe('MissionControl quality rows', () => {
    afterEach(() => vi.unstubAllGlobals());

    it('puts a wrong chatbot first', async () => {
        expect(await atRiskText(entry('chatbot-qa', 'error', 'measured', 0.3)))
            .toMatch(/chatbot-qa · error.*readme-drift · error.*\+2 more/);
    });

    it('keeps a chatbot outage on screen', async () => {
        expect(await atRiskText(entry('chatbot-qa', 'warn', 'outage', 0.3)))
            .toMatch(/readme-drift · error.*chatbot-qa · measurement outage.*\+2 more/);
    });

    it('folds an unmeasured chatbot like any other warning', async () => {
        const text = await atRiskText(entry('chatbot-qa', 'warn', 'not_measured', 0.3));
        expect(text).toMatch(/readme-drift · error.*embeddings · not measured.*\+2 more/);
        expect(text).not.toContain('chatbot-qa');
    });

    it('shows no quality row when nothing regressed', async () => {
        expect(await atRiskText()).not.toContain('QA');
    });
});
