import { useEffect, useState, useMemo, useCallback } from 'react';
import { useNavigate } from 'react-router-dom';
import { useNotifications } from '../context/NotificationContext';
import {
  listMissionSummaries,
  createMission,
  updateMission,
  deleteMission,
  purgeMission,
  restartMission,
  retryMissionLanding,
  transitionMission,
  getMissionDiff,
  getMissionLog,
  listAllCaptains,
  listAllVessels,
  listAllVoyages,
} from '../api/client';
import type { MissionSummary, Vessel, Captain, MissionMode, Voyage } from '../types/models';
import Pagination from '../components/shared/Pagination';
import LoadingIndicator from '../components/shared/LoadingIndicator';
import ActionMenu from '../components/shared/ActionMenu';
import StatusBadge from '../components/shared/StatusBadge';
import ConfirmDialog from '../components/shared/ConfirmDialog';
import DeleteProgressDialog from '../components/shared/DeleteProgressDialog';
import { useDeleteProgress } from '../lib/useDeleteProgress';
import JsonViewer from '../components/shared/JsonViewer';
import PageHeader from '../components/shared/PageHeader';
import AutoRefreshSelect from '../components/shared/AutoRefreshSelect';
import { useAutoRefresh } from '../lib/useAutoRefresh';
import { useLoadError } from '../lib/useLoadError';
import { useLatestRequest } from '../lib/useLatestRequest';
import { useServerPaging } from '../lib/useServerPaging';
import { useVisibleSelection } from '../lib/useVisibleSelection';
import DiffViewer from '../components/shared/DiffViewer';
import LogViewer from '../components/shared/LogViewer';
import ErrorModal from '../components/shared/ErrorModal';
import RefreshButton from '../components/shared/RefreshButton';
import CopyButton from '../components/shared/CopyButton';
import { useLocale } from '../context/LocaleContext';
import {
  MISSION_STATUSES, filterMissions, loadAllMissionSummaries, missionServerFilters, needsFullMissionList, sortMissions,
  type MissionSortDir, type MissionSortField,
} from '../lib/missionList';

type SortDir = MissionSortDir;
type SortField = MissionSortField;

export default function Missions() {
  const navigate = useNavigate();
  const { t, formatRelativeTime, formatDateTime } = useLocale();
  const [missions, setMissions] = useState<MissionSummary[]>([]);
  const [vessels, setVessels] = useState<Vessel[]>([]);
  const [captains, setCaptains] = useState<Captain[]>([]);
  const [voyages, setVoyages] = useState<Voyage[]>([]);
  const [loading, setLoading] = useState(true);
  const { error, setError, loadFailed, loadSucceeded } = useLoadError();
  const { pushToast } = useNotifications();

  // Pagination: server-side for the default creation-time order, client-side over every mission otherwise
  const { pageNumber, pageSize, totalPages, totalRecords, setPageNumber, setPageSize, acceptPage } = useServerPaging();

  // Server-side status filter
  const [statusFilter, setStatusFilter] = useState('');

  // Modal
  const [showForm, setShowForm] = useState(false);
  const [formData, setFormData] = useState<{ title: string; description: string; vesselId: string; priority: number; mode: MissionMode }>({ title: '', description: '', vesselId: '', priority: 100, mode: 'Implementation' });

  // JSON viewer
  const [jsonData, setJsonData] = useState<{ open: boolean; title: string; data: unknown }>({ open: false, title: '', data: null });

  // Confirm dialog
  const [confirm, setConfirm] = useState<{ open: boolean; title: string; message: string; onConfirm: () => void }>({ open: false, title: '', message: '', onConfirm: () => {} });
  const deleteProgress = useDeleteProgress();

  // Diff/Log modals
  const [diffModal, setDiffModal] = useState<{ title: string; rawDiff: string } | null>(null);
  const [logModal, setLogModal] = useState<{ title: string; missionId: string; content: string; totalLines?: number; loading: boolean } | null>(null);

  // Transition modal
  const [transitionModal, setTransitionModal] = useState<{ missionId: string; currentStatus: string } | null>(null);
  const [transitionTarget, setTransitionTarget] = useState('');

  // Selection

  // Sorting
  const [sortField, setSortField] = useState<SortField>('createdUtc');
  const [sortDir, setSortDir] = useState<SortDir>('desc');

  // Column filters
  const [colFilters, setColFilters] = useState({ title: '', status: '', branch: '' });


  // Lookups
  const vesselMap = useMemo(() => {
    const m = new Map<string, string>();
    vessels.forEach(v => m.set(v.id, v.name));
    return m;
  }, [vessels]);

  const captainMap = useMemo(() => {
    const m = new Map<string, string>();
    captains.forEach(c => m.set(c.id, c.name));
    return m;
  }, [captains]);

  const voyageMap = useMemo(() => {
    const m = new Map<string, string>();
    voyages.forEach(v => {
      const title = v.title?.trim();
      if (title) m.set(v.id, title);
    });
    return m;
  }, [voyages]);

  const vesselName = useCallback((id: string | null) => (id ? vesselMap.get(id) || id.substring(0, 8) : '-'), [vesselMap]);
  const captainName = useCallback((id: string | null) => (id ? captainMap.get(id) || id.substring(0, 8) : '-'), [captainMap]);
  const voyageTitle = useCallback((id: string) => voyageMap.get(id) || id, [voyageMap]);

  const fullList = needsFullMissionList(colFilters, sortField);

  // The server filters by status and orders by creation time. Any other filter or sort loads every mission (at the
  // server page cap) and filters, sorts and pages on the client, so the result covers all missions, not one page.
  // Only the newest load writes the list, so a slow full-list read cannot replace a later page read.
  const requests = useLatestRequest();
  const load = useCallback(async () => {
    const request = requests.begin();
    try {
      setLoading(true);
      const filters = missionServerFilters(statusFilter, sortField === 'createdUtc' ? sortDir : 'desc');
      if (fullList) {
        const all = await loadAllMissionSummaries(listMissionSummaries, filters);
        if (!request.isCurrent()) return;
        setMissions(all);
      } else {
        const result = await listMissionSummaries({ pageNumber, pageSize, filters });
        if (!request.isCurrent()) return;
        if (!acceptPage(result)) return;
        setMissions(result.objects || []);
      }
      loadSucceeded();
    } catch {
      if (request.isCurrent()) loadFailed(t('Failed to load missions.'));
    } finally {
      if (request.isCurrent()) setLoading(false);
    }
  }, [acceptPage, requests, fullList, pageNumber, pageSize, statusFilter, sortField, sortDir, t]);

  useEffect(() => {
    listAllVessels().then(setVessels).catch(() => {});
    listAllCaptains().then(setCaptains).catch(() => {});
    listAllVoyages().then(setVoyages).catch(() => {});
  }, []);

  useEffect(() => { load(); }, [load]);
  const { seconds: refreshSeconds, setSeconds: setRefreshSeconds } = useAutoRefresh('missions', load);

  // Rows on screen: the server page as returned, or the filtered and sorted full list sliced to the current page.
  const clientRows = useMemo(
    () => (fullList ? sortMissions(filterMissions(missions, colFilters), sortField, sortDir) : missions),
    [fullList, missions, colFilters, sortField, sortDir],
  );
  const clientTotalPages = Math.max(1, Math.ceil(clientRows.length / pageSize));
  const currentPage = fullList ? Math.min(pageNumber, clientTotalPages) : pageNumber;
  const sorted = useMemo(
    () => (fullList ? clientRows.slice((currentPage - 1) * pageSize, currentPage * pageSize) : clientRows),
    [fullList, clientRows, currentPage, pageSize],
  );
  const shownTotalPages = fullList ? clientTotalPages : totalPages;
  const shownTotalRecords = fullList ? clientRows.length : totalRecords;

  function handleSort(field: SortField) {
    if (sortField === field) setSortDir(d => d === 'asc' ? 'desc' : 'asc');
    else { setSortField(field); setSortDir('asc'); }
    setPageNumber(1);
  }

  function setColumnFilter(key: 'title' | 'status' | 'branch', value: string) {
    setColFilters(f => ({ ...f, [key]: value }));
    setPageNumber(1);
  }

  function sortIcon(field: SortField) {
    if (sortField !== field) return '';
    return sortDir === 'asc' ? ' \u25B2' : ' \u25BC';
  }

  // Selection: only missions the filters show.
  const visibleIds = useMemo(() => sorted.map(m => m.id), [sorted]);
  const { selected, setSelected, allSelected, toggleSelect, selectAll, clearSelection } = useVisibleSelection(visibleIds);

  // Create
  function openCreate() {
    setFormData({ title: '', description: '', vesselId: '', priority: 100, mode: 'Implementation' });
    setShowForm(true);
  }

  async function handleSubmit(e: React.FormEvent) {
    e.preventDefault();
    try {
      await createMission(formData);
      setShowForm(false);
      pushToast('success', t('Mission "{{title}}" created.', { title: formData.title }));
      load();
    } catch { setError(t('Create failed.')); }
  }

  // Actions
  function handleDelete(id: string, title: string) {
    setConfirm({
      open: true,
      title: t('Cancel Mission'),
      message: t('Cancel mission "{{title}}"? The mission will be set to Cancelled status but remains in the database. Use Purge to permanently remove it.', { title }),
      onConfirm: async () => {
        setConfirm(c => ({ ...c, open: false }));
        try {
          await deleteMission(id);
          pushToast('warning', t('Mission "{{title}}" cancelled.', { title }));
          load();
        } catch { setError(t('Cancel failed.')); }
      },
    });
  }

  function handlePurge(id: string, title: string) {
    setConfirm({
      open: true,
      title: t('Purge Mission'),
      message: t('Purge mission "{{title}}"? This will permanently remove it and clean up all associated resources. This cannot be undone.', { title }),
      onConfirm: async () => {
        setConfirm(c => ({ ...c, open: false }));
        await deleteProgress.run(t('Purging mission'), async () => {
          await purgeMission(id);
          pushToast('warning', t('Mission "{{title}}" purged.', { title }));
          load();
        });
      },
    });
  }

  function handleBulkDelete() {
    setConfirm({
      open: true,
      title: t('Delete Selected Missions'),
      message: t('Delete {{count}} selected mission(s)? This cannot be undone.', { count: selected.length }),
      onConfirm: async () => {
        setConfirm(c => ({ ...c, open: false }));
        const ids = [...selected];
        setSelected([]);
        await deleteProgress.run(t('Purging {{count}} missions', { count: ids.length }), async () => {
          let failed = 0;
          for (const id of ids) {
            try { await purgeMission(id); } catch { failed++; }
          }
          const success = ids.length - failed;
          if (success > 0) {
            pushToast(failed > 0 ? 'warning' : 'success', failed > 0
              ? t('Purged {{success}} missions. {{failed}} failed.', { success, failed })
              : t('Purged {{success}} missions.', { success }));
          }
          if (failed > 0) setError(t('Deleted {{success}} missions, {{failed}} failed.', { success: ids.length - failed, failed }));
          load();
        });
      },
    });
  }

  async function handleRestart(m: MissionSummary) {
    try {
      await restartMission(m.id);
      pushToast('success', t('Mission "{{title}}" restarted.', { title: m.title }));
      load();
    } catch { setError(t('Restart failed.')); }
  }

  async function handleRetryLanding(m: MissionSummary) {
    try {
      await retryMissionLanding(m.id);
      pushToast('success', t('Landing succeeded for "{{title}}"', { title: m.title }));
      load();
    } catch (e) { setError(e instanceof Error ? e.message : t('Retry landing failed.')); }
  }

  async function handleViewDiff(id: string) {
    try {
      const result = await getMissionDiff(id);
      setDiffModal({ title: t('Mission Diff'), rawDiff: result?.diff || '' });
    } catch {
      setDiffModal({ title: t('Mission Diff'), rawDiff: '' });
    }
  }

  async function handleViewLog(missionId: string, title: string, lineCount = 200) {
    setLogModal({ title, missionId, content: '', loading: true });
    try {
      const result = await getMissionLog(missionId, lineCount);
      setLogModal(prev => prev ? { ...prev, content: result.log || t('No log output'), totalLines: result.totalLines, loading: false } : null);
    } catch (e: unknown) {
      setLogModal(prev => prev ? { ...prev, content: t('Log unavailable: {{message}}', { message: e instanceof Error ? e.message : String(e) }), loading: false } : null);
    }
  }

  async function handleTransition() {
    if (!transitionModal || !transitionTarget) return;
    try {
      await transitionMission(transitionModal.missionId, { status: transitionTarget });
      const missionTitle = missions.find(m => m.id === transitionModal.missionId)?.title;
      setTransitionModal(null);
      setTransitionTarget('');
      pushToast('success', missionTitle
        ? t('Mission "{{title}}" moved to {{status}}.', { title: missionTitle, status: transitionTarget })
        : t('Mission status changed to {{status}}.', { status: transitionTarget }));
      load();
    } catch { setError(t('Transition failed.')); }
  }

  return (
    <div>
      <PageHeader
        title={t('Missions')}
        subtitle={t('Individual work units assigned to captains')}
        actions={(
          <>
            <select className="filter-select" value={statusFilter} onChange={e => { setStatusFilter(e.target.value); setPageNumber(1); }} title={t('Filter by status')}>
              <option value="">{t('All Statuses')}</option>
              {MISSION_STATUSES.map(s => <option key={s} value={s}>{t(s)}</option>)}
            </select>
            <AutoRefreshSelect seconds={refreshSeconds} onChange={setRefreshSeconds} />
            <RefreshButton onRefresh={load} title="Refresh mission data" />
            {selected.length > 0 && (
              <button className="btn btn-sm btn-danger" onClick={handleBulkDelete}>
                {t('Delete Selected')} ({selected.length})
              </button>
            )}
            <button className="btn btn-primary btn-sm" onClick={openCreate}>+ {t('Mission')}</button>
          </>
        )}
      />

      <ErrorModal error={error} onClose={() => setError('')} />

      {/* Create Modal */}
      {showForm && (
        <div className="modal-overlay" onClick={() => setShowForm(false)}>
          <form className="modal" onClick={e => e.stopPropagation()} onSubmit={handleSubmit}>
            <h3>{t('Create Mission')}</h3>
            <label>{t('Title')}<input value={formData.title} onChange={e => setFormData({ ...formData, title: e.target.value })} required /></label>
            <label>{t('Description')}<textarea value={formData.description} onChange={e => setFormData({ ...formData, description: e.target.value })} rows={3} /></label>
            <label>{t('Vessel')}
              <select value={formData.vesselId} onChange={e => setFormData({ ...formData, vesselId: e.target.value })} required>
                <option value="">{t('Select a vessel...')}</option>
                {vessels.map(v => <option key={v.id} value={v.id}>{v.name}</option>)}
              </select>
            </label>
            <label>{t('Mode')}
              <select value={formData.mode} onChange={e => setFormData({ ...formData, mode: e.target.value as MissionMode })}>
                <option value="Implementation">{t('Implementation')}</option>
                <option value="Audit">{t('Audit (read-only)')}</option>
                <option value="Research">{t('Research (read-only)')}</option>
              </select>
            </label>
            <label>{t('Priority')}<input type="number" value={formData.priority} onChange={e => setFormData({ ...formData, priority: Number(e.target.value) })} /></label>
            <div className="modal-actions">
              <button type="submit" className="btn btn-primary">{t('Create')}</button>
              <button type="button" className="btn" onClick={() => setShowForm(false)}>{t('Cancel')}</button>
            </div>
          </form>
        </div>
      )}

      {/* Transition Modal */}
      {transitionModal && (
        <div className="modal-overlay" onClick={() => setTransitionModal(null)}>
          <div className="modal" onClick={e => e.stopPropagation()}>
            <h3>{t('Transition Mission Status')}</h3>
            <p>{t('Current status:')} <strong>{t(transitionModal.currentStatus)}</strong></p>
            <label>{t('New Status')}
              <select value={transitionTarget} onChange={e => setTransitionTarget(e.target.value)}>
                <option value="">{t('Select status...')}</option>
                {MISSION_STATUSES.filter(s => s !== transitionModal.currentStatus).map(s => <option key={s} value={s}>{t(s)}</option>)}
              </select>
            </label>
            <div className="modal-actions">
              <button className="btn btn-primary" onClick={handleTransition} disabled={!transitionTarget}>{t('Transition')}</button>
              <button className="btn" onClick={() => setTransitionModal(null)}>{t('Cancel')}</button>
            </div>
          </div>
        </div>
      )}

      <JsonViewer open={jsonData.open} title={jsonData.title} data={jsonData.data} onClose={() => setJsonData({ open: false, title: '', data: null })} />
      <DeleteProgressDialog state={deleteProgress.state} onRetry={deleteProgress.retry} onDismiss={deleteProgress.dismiss} />
      <ConfirmDialog open={confirm.open} title={confirm.title} message={confirm.message}
        onConfirm={confirm.onConfirm} onCancel={() => setConfirm(c => ({ ...c, open: false }))} />
      <DiffViewer open={diffModal !== null} title={diffModal?.title ?? ''} rawDiff={diffModal?.rawDiff ?? ''} onClose={() => setDiffModal(null)} />
      <LogViewer
        open={logModal !== null}
        title={logModal?.title ?? ''}
        content={logModal?.content ?? ''}
        totalLines={logModal?.totalLines}
        loading={logModal?.loading}
        onClose={() => setLogModal(null)}
        onRefresh={logModal ? () => handleViewLog(logModal.missionId, logModal.title) : undefined}
        onLineCountChange={logModal ? (lines) => handleViewLog(logModal.missionId, logModal.title, lines) : undefined}
      />

      {loading && missions.length === 0 && <LoadingIndicator fullHeight label={t('Loading missions...')} />}
      {!loading && missions.length === 0 && <p className="text-dim">{t('No missions found.')}</p>}

      {missions.length > 0 && (
        <>
          <Pagination pageNumber={currentPage} pageSize={pageSize} totalPages={shownTotalPages}
            totalRecords={shownTotalRecords}
            onPageChange={p => setPageNumber(p)} onPageSizeChange={s => { setPageSize(s); setPageNumber(1); }} />

          <div className="table-wrap">
            <table>
              <thead>
                <tr>
                  <th className="col-checkbox">
                    <input type="checkbox" checked={allSelected} onChange={e => e.target.checked ? selectAll() : clearSelection()} title={t('Select all missions')} />
                  </th>
                  <th className="sortable" onClick={() => handleSort('title')} title={t('Mission title -- click to sort')}>
                    {t('Title')}{sortIcon('title')}
                  </th>
                  <th>{t('ID')}</th>
                  <th className="sortable" onClick={() => handleSort('status')} title={t('Status -- click to sort')}>
                    {t('Status')}{sortIcon('status')}
                  </th>
                  <th className="sortable" onClick={() => handleSort('priority')} title={t('Priority -- click to sort')}>
                    {t('Priority')}{sortIcon('priority')}
                  </th>
                  <th>{t('Vessel')}</th>
                  <th>{t('Captain')}</th>
                  <th>{t('Voyage')}</th>
                  <th>{t('Branch')}</th>
                  <th className="sortable" onClick={() => handleSort('createdUtc')} title={t('When the mission was created. Hover a cell for the exact time. Click to sort.')}>
                    {t('Created')}{sortIcon('createdUtc')}
                  </th>
                  <th title={t('When a captain started the mission. Shows - until it starts. Hover a cell for the exact time.')}>{t('Started')}</th>
                  <th title={t('When the mission finished (Complete, Failed or Cancelled). Shows - until it finishes. Hover a cell for the exact time.')}>{t('Completed')}</th>
                  <th className="text-right">{t('Actions')}</th>
                </tr>
                <tr className="column-filter-row">
                  <td></td>
                  <td><input type="text" className="col-filter" value={colFilters.title} onChange={e => setColumnFilter('title', e.target.value)} placeholder={t('Search...')} /></td>
                  <td></td>
                  <td><input type="text" className="col-filter" value={colFilters.status} onChange={e => setColumnFilter('status', e.target.value)} placeholder={t('Search...')} /></td>
                  <td></td>
                  <td></td>
                  <td></td>
                  <td></td>
                  <td><input type="text" className="col-filter" value={colFilters.branch} onChange={e => setColumnFilter('branch', e.target.value)} placeholder={t('Search...')} /></td>
                  <td></td>
                  <td></td>
                  <td></td>
                  <td></td>
                </tr>
              </thead>
              <tbody>
                {sorted.map(m => (
                  <tr key={m.id} className="clickable" onClick={() => navigate(`/missions/${m.id}`)}>
                    <td className="col-checkbox" onClick={e => e.stopPropagation()}>
                      <input type="checkbox" checked={selected.includes(m.id)} onChange={() => toggleSelect(m.id)} title={t('Select this mission')} />
                    </td>
                    <td className="truncate-cell" style={{ maxWidth: 240 }} title={m.title}>
                      <strong className="truncate-text">
                        {m.title}
                      </strong>
                    </td>
                    <td className="mono text-dim table-id-cell">
                      <span className="id-display">
                        <span className="id-value" title={m.id}>{m.id}</span>
                        <CopyButton text={m.id} onClick={e => e.stopPropagation()} />
                      </span>
                    </td>
                    <td>
                      <StatusBadge status={m.status} />
                    </td>
                    <td>{m.priority}</td>
                    <td onClick={e => e.stopPropagation()}>
                      {m.vesselId ? (
                        <a href="#" onClick={e => { e.preventDefault(); navigate(`/vessels/${m.vesselId}`); }}>{vesselName(m.vesselId)}</a>
                      ) : '-'}
                    </td>
                    <td onClick={e => e.stopPropagation()}>
                      {m.captainId ? (
                        <a href="#" onClick={e => { e.preventDefault(); navigate(`/captains/${m.captainId}`); }}>{captainName(m.captainId)}</a>
                      ) : '-'}
                    </td>
                    <td onClick={e => e.stopPropagation()}>
                      {m.voyageId ? (
                          <a href="#" title={m.voyageId} onClick={e => { e.preventDefault(); navigate(`/voyages/${m.voyageId}`); }}>{voyageTitle(m.voyageId)}</a>
                      ) : '-'}
                    </td>
                    <td className="mono text-dim table-url-cell" title={m.branchName || ''}>
                      {m.branchName ? (
                        <span className="id-display">
                          <span className="url-value">{m.branchName}</span>
                          <CopyButton text={m.branchName} onClick={e => e.stopPropagation()} title="Copy branch" />
                        </span>
                      ) : '-'}
                    </td>
                    <td className="text-dim" style={{ whiteSpace: 'nowrap' }} title={formatDateTime(m.createdUtc)}>{formatRelativeTime(m.createdUtc)}</td>
                    <td className="text-dim" style={{ whiteSpace: 'nowrap' }} title={m.startedUtc ? formatDateTime(m.startedUtc) : ''}>
                      {m.startedUtc ? formatRelativeTime(m.startedUtc) : '-'}
                    </td>
                    <td className="text-dim" style={{ whiteSpace: 'nowrap' }} title={m.completedUtc ? formatDateTime(m.completedUtc) : ''}>
                      {m.completedUtc ? formatRelativeTime(m.completedUtc) : '-'}
                    </td>
                    <td className="text-right" onClick={e => e.stopPropagation()}>
                      <ActionMenu id={`mission-${m.id}`} items={[
                        { label: 'View Detail', onClick: () => navigate(`/missions/${m.id}`) },
                        { label: 'Edit', onClick: () => navigate(`/missions/${m.id}`) },
                        { label: 'Restart', onClick: () => handleRestart(m) },
                        ...((m.status === 'WorkProduced' || m.status === 'LandingFailed') ? [{ label: 'Retry Landing', onClick: () => handleRetryLanding(m) }] : []),
                        { label: 'View Diff', onClick: () => handleViewDiff(m.id) },
                        { label: 'View Log', onClick: () => handleViewLog(m.id, `Log: ${m.title}`) },
                        { label: 'Transition Status', onClick: () => { setTransitionModal({ missionId: m.id, currentStatus: m.status }); setTransitionTarget(''); } },
                        { label: 'View JSON', onClick: () => setJsonData({ open: true, title: `Mission: ${m.title}`, data: m }) },
                        { label: 'Cancel', danger: true, onClick: () => handleDelete(m.id, m.title) },
                        { label: 'Purge (permanent)', danger: true, onClick: () => handlePurge(m.id, m.title) },
                      ]} />
                    </td>
                  </tr>
                ))}
                {sorted.length === 0 && (
                  <tr><td colSpan={13} className="text-dim">{t('No missions match the current filters.')}</td></tr>
                )}
              </tbody>
            </table>
          </div>
        </>
      )}
    </div>
  );
}
