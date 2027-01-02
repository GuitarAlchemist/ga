import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import GAChatPanel from '../GAChatPanel';

/** The SDK callbacks these tests play, with the only fields the hook reads. */
interface RunEvents {
  onRunStartedEvent(): void;
  onRunFinishedEvent(): void;
  onRunErrorEvent(params: { event: { message: string; code?: string } }): void;
  onRunFailed(params: { error: Error }): void;
}

const agent = vi.hoisted(() => ({ runAgent: vi.fn(), abortRun: vi.fn() }));

// Each test plays the callbacks the SDK would call; no network.
vi.mock('@ag-ui/client', () => ({
  HttpAgent: class {
    addMessage = vi.fn();
    abortRun = agent.abortRun;
    runAgent = agent.runAgent;
  },
}));

const nextRun = (run: (events: RunEvents) => void | Promise<void>) =>
  agent.runAgent.mockImplementationOnce(async (_params: unknown, events: RunEvents) => run(events));

const ask = async (question: string) => {
  await userEvent.type(screen.getByRole('textbox'), `${question}{Enter}`);
};

const expectReadyForANewQuestion = async () => {
  await waitFor(() => expect(screen.getByRole('textbox')).toBeEnabled());
  expect(screen.queryByText('thinking…')).not.toBeInTheDocument();
  expect(screen.queryByText('generating…')).not.toBeInTheDocument();
};

describe('GAChatPanel when a run does not finish', () => {
  beforeEach(() => {
    agent.runAgent.mockReset();
    agent.abortRun.mockReset();
    render(<GAChatPanel agentUrl="http://localhost:7001/agent" />);
  });

  it('shows only the error when the request fails', async () => {
    nextRun(events => {
      events.onRunStartedEvent();
      events.onRunFailed({ error: new Error('network error') });
    });
    await ask('C major');

    expect(await screen.findByText('network error')).toBeInTheDocument();
    await expectReadyForANewQuestion();
  });

  it('shows only the error when the server sends RUN_ERROR', async () => {
    nextRun(events => {
      events.onRunStartedEvent();
      events.onRunErrorEvent({ event: { message: 'Service is busy. Please try again.', code: 'SERVICE_BUSY' } });
    });
    await ask('C major');

    expect(await screen.findByText('Service is busy. Please try again.')).toBeInTheDocument();
    await expectReadyForANewQuestion();
  });

  it('reports a stream that closes without an outcome', async () => {
    nextRun(events => events.onRunStartedEvent());
    await ask('C major');

    expect(await screen.findByText(/connection closed/i)).toBeInTheDocument();
    await expectReadyForANewQuestion();
  });

  it('clears the error when a new question succeeds', async () => {
    nextRun(events => { events.onRunFailed({ error: new Error('network error') }); });
    await ask('C major');
    await screen.findByText('network error');

    nextRun(events => {
      events.onRunStartedEvent();
      events.onRunFinishedEvent();
    });
    await ask('G major');

    expect(await screen.findByText(/complete/)).toBeInTheDocument();
    expect(screen.queryByText('network error')).not.toBeInTheDocument();
    await expectReadyForANewQuestion();
  });

  it.each([
    ['before the answer', (events: RunEvents) =>
      events.onRunFailed({ error: new DOMException('signal is aborted', 'AbortError') })],
    ['while the answer streams', (events: RunEvents) =>
      events.onRunErrorEvent({ event: { message: 'signal is aborted', code: 'abort' } })],
  ])('shows no error when the user stops %s', async (_when, stop) => {
    nextRun(async events => {
      events.onRunStartedEvent();
      await new Promise<void>(resolve => agent.abortRun.mockImplementationOnce(resolve));
      stop(events);
    });
    await ask('C major');
    await screen.findByText('thinking…');

    await userEvent.click(screen.getByRole('button'));

    await expectReadyForANewQuestion();
    expect(screen.queryByText(/aborted|connection closed/)).not.toBeInTheDocument();
  });
});
