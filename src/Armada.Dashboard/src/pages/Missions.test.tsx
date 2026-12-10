import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import Missions from './Missions';
import { listCaptains, listMissionSummaries, listVessels, listVoyages } from '../api/client';
import { deferred } from '../test/routeRace';

vi.mock('../api/client', async () => (await import('../test/clientMock')).withAllPages({
  listMissionSummaries: vi.fn(),
  createMission: vi.fn(),
  updateMission: vi.fn(),
  deleteMission: vi.fn(),
  purgeMission: vi.fn(),
  restartMission: vi.fn(),
  retryMissionLanding: vi.fn(),
  transitionMission: vi.fn(),
  getMissionDiff: vi.fn(),
  getMissionLog: vi.fn(),
  listVessels: vi.fn(),
  listCaptains: vi.fn(),
  listVoyages: vi.fn(),
}));

vi.mock('../context/LocaleContext', () => {
  const locale = {
    t: (text: string, params?: Record<string, string | number | null | undefined>) =>
      params
        ? Object.entries(params).reduce((current, [key, value]) => current.split(`{{${key}}}`).join(String(value ?? '')), text)
        : text,
    formatDateTime: (value: string | null | undefined) => value ?? '',
    formatRelativeTime: (value: string | null | undefined) => value ?? '',
  };
  return { useLocale: () => locale };
});

vi.mock('../context/NotificationContext', () => {
  const notifications = { pushToast: vi.fn() };
  return { useNotifications: () => notifications };
});

function summary(id: string, title: string, createdUtc: string) {
  return { id, title, status: 'Pending', priority: 100, vesselId: null, captainId: null, voyageId: null, branchName: null, createdUtc };
}

// Two server pages at the page cap: the newest page holds no match, the older page holds the only one.
const serverPages = [
  [summary('msn_new', 'Refresh docs', '2026-09-15T10:00:00Z')],
  [summary('msn_old', 'Port Alpha decoder', '2026-09-01T10:00:00Z')],
];

function renderMissions() {
  return render(
    <MemoryRouter>
      <Missions />
    </MemoryRouter>,
  );
}

describe('Missions list', () => {
  beforeEach(() => {
    localStorage.clear();
    vi.mocked(listVessels).mockResolvedValue({ objects: [] } as never);
    vi.mocked(listCaptains).mockResolvedValue({ objects: [] } as never);
    vi.mocked(listVoyages).mockResolvedValue({ objects: [] } as never);
    vi.mocked(listMissionSummaries).mockImplementation(async (params) => {
      const pageNumber = params?.pageNumber ?? 1;
      if ((params?.pageSize ?? 0) < 1000) {
        return { success: true, pageNumber: 1, pageSize: params?.pageSize ?? 25, totalPages: 2, totalRecords: 2, totalMs: 1, objects: serverPages[0] } as never;
      }
      return { success: true, pageNumber, pageSize: 1000, totalPages: 2, totalRecords: 2, totalMs: 1, objects: serverPages[pageNumber - 1] } as never;
    });
  });

  afterEach(() => {
    vi.clearAllMocks();
  });

  it('offers the LandingFailed and PullRequestOpen statuses in the status filter', async () => {
    renderMissions();
    const filter = await screen.findByTitle('Filter by status') as HTMLSelectElement;
    const values = Array.from(filter.options).map((option) => option.value);
    expect(values).toContain('LandingFailed');
    expect(values).toContain('PullRequestOpen');
  });

  it('pages on the server in creation order', async () => {
    renderMissions();
    expect(await screen.findByText('Refresh docs')).toBeInTheDocument();
    expect(listMissionSummaries).toHaveBeenCalledWith(expect.objectContaining({
      pageNumber: 1,
      pageSize: 25,
      filters: { order: 'CreatedDescending' },
    }));
  });

  it('shows when each mission was created, started and completed, with - until it starts or finishes', async () => {
    const running = { ...summary('msn_running', 'Fix the login flow', '2026-10-01T00:00:00Z'), startedUtc: '2026-10-01T00:05:00Z', completedUtc: null };
    const done = { ...summary('msn_done', 'Ship the docs', '2026-09-30T00:00:00Z'), startedUtc: '2026-09-30T00:01:00Z', completedUtc: '2026-09-30T02:00:00Z' };
    const queued = { ...summary('msn_queued', 'Queued work', '2026-09-29T00:00:00Z'), startedUtc: null, completedUtc: null };
    vi.mocked(listMissionSummaries).mockResolvedValue({
      success: true, pageNumber: 1, pageSize: 25, totalPages: 1, totalRecords: 3, totalMs: 1,
      objects: [running, done, queued],
    } as never);

    renderMissions();
    const runningRow = (await screen.findByText('Fix the login flow')).closest('tr')!;
    for (const name of ['Created', 'Started', 'Completed']) {
      expect(screen.getByRole('columnheader', { name: new RegExp('^' + name) })).toBeInTheDocument();
    }
    expect(within(runningRow).getByText('2026-10-01T00:00:00Z')).toHaveAttribute('title', '2026-10-01T00:00:00Z');
    expect(within(runningRow).getByText('2026-10-01T00:05:00Z')).toHaveAttribute('title', '2026-10-01T00:05:00Z');

    const doneRow = screen.getByText('Ship the docs').closest('tr')!;
    expect(within(doneRow).getByText('2026-09-30T02:00:00Z')).toHaveAttribute('title', '2026-09-30T02:00:00Z');

    const headers = screen.getAllByRole('columnheader').map((header) => header.textContent ?? '');
    const queuedCells = within(screen.getByText('Queued work').closest('tr')!).getAllByRole('cell');
    expect(queuedCells[headers.findIndex((text) => text.startsWith('Started'))]).toHaveTextContent(/^-$/);
    expect(queuedCells[headers.findIndex((text) => text.startsWith('Completed'))]).toHaveTextContent(/^-$/);
    expect(queuedCells[headers.findIndex((text) => text.startsWith('Created'))]).toHaveTextContent('2026-09-29T00:00:00Z');
  });

  it('sorts by the Created column on the server, newest first then oldest first', async () => {
    renderMissions();
    expect(await screen.findByText('Refresh docs')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('columnheader', { name: /^Created/ }));
    await waitFor(() => expect(listMissionSummaries).toHaveBeenLastCalledWith(expect.objectContaining({
      pageSize: 25,
      filters: { order: 'CreatedAscending' },
    })));
  });

  it('links the voyage title and falls back to the voyage id', async () => {
    vi.mocked(listVoyages).mockResolvedValue({
      objects: [{ id: 'vyg_named', title: 'Decoder voyage' }, { id: 'vyg_blank', title: '  ' }],
    } as never);
    const linked = { ...summary('msn_linked', 'Linked mission', '2026-09-15T10:00:00Z'), voyageId: 'vyg_named' };
    const blank = { ...summary('msn_blank', 'Untitled voyage', '2026-09-14T10:00:00Z'), voyageId: 'vyg_blank' };
    vi.mocked(listMissionSummaries).mockResolvedValue({
      success: true, pageNumber: 1, pageSize: 25, totalPages: 1, totalRecords: 2, totalMs: 1,
      objects: [linked, blank],
    } as never);

    renderMissions();
    expect(await screen.findByRole('link', { name: 'Decoder voyage' })).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'vyg_blank' })).toBeInTheDocument();
  });

  it('finds a title match outside the current server page', async () => {
    renderMissions();
    expect(await screen.findByText('Refresh docs')).toBeInTheDocument();

    fireEvent.change(screen.getAllByPlaceholderText('Search...')[0], { target: { value: 'alpha' } });

    expect(await screen.findByText('Port Alpha decoder')).toBeInTheDocument();
    expect(screen.queryByText('Refresh docs')).not.toBeInTheDocument();
    await waitFor(() => expect(listMissionSummaries).toHaveBeenCalledWith(expect.objectContaining({ pageNumber: 2, pageSize: 1000 })));
  });

  it('sorts by title across every mission, not only the current server page', async () => {
    renderMissions();
    expect(await screen.findByText('Refresh docs')).toBeInTheDocument();

    fireEvent.click(screen.getByTitle('Mission title -- click to sort'));

    expect(await screen.findByText('Port Alpha decoder')).toBeInTheDocument();
    const titles = screen.getAllByRole('row').slice(2).map((row) => row.querySelector('strong')?.textContent).filter(Boolean);
    expect(titles).toEqual(['Port Alpha decoder', 'Refresh docs']);
  });

  it('keeps the server page when a full-list read started earlier responds last', async () => {
    const fullList = deferred<unknown>();
    vi.mocked(listMissionSummaries).mockImplementation((async (params?: { pageSize?: number }) => {
      if ((params?.pageSize ?? 0) >= 1000) return fullList.promise;
      return { success: true, pageNumber: 1, pageSize: 25, totalPages: 1, totalRecords: 1, totalMs: 1, objects: serverPages[0] };
    }) as never);
    renderMissions();
    expect(await screen.findByText('Refresh docs')).toBeInTheDocument();

    const search = screen.getAllByPlaceholderText('Search...')[0];
    fireEvent.change(search, { target: { value: 'alpha' } });
    await waitFor(() => expect(listMissionSummaries).toHaveBeenCalledWith(expect.objectContaining({ pageSize: 1000 })));
    fireEvent.change(search, { target: { value: '' } });
    expect(await screen.findByText('Refresh docs')).toBeInTheDocument();

    await act(async () => {
      fullList.resolve({ success: true, pageNumber: 1, pageSize: 1000, totalPages: 1, totalRecords: 2, totalMs: 1, objects: [...serverPages[0], ...serverPages[1]] });
    });
    expect(screen.getByText('Refresh docs')).toBeInTheDocument();
    expect(screen.queryByText('Port Alpha decoder')).not.toBeInTheDocument();
  });
});
