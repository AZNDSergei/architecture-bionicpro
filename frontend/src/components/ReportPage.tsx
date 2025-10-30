import React, { useState, useEffect } from 'react';

type ReportRow = {
  user_id: string;
  full_name: string;
  email: string;
  segment: string | null;
  product_model: string | null;
  last_ordered_at: string | null;
  active_prosthesis: number | null;
  fittings_count_30d: number | null;
  tune_sessions_90d: number | null;
  last_tune_ts: string | null;
  events_cnt_24h: number | null;
  latency_p95_24h: number | null;
  signal_quality_avg_24h: number | null;
  battery_avg_soc_24h: number | null;
  realtime_enabled_share: number | null;
  last_fw_version: string | null;
  last_event_ts: string | null;
};

type ReportMeta = { url: string; cached: boolean; version: string; user_id: string };

const API_BASE = (process as any).env.REACT_APP_API_URL || 'http://localhost:8000';

function toNum(v: any): number | null {
  if (v === null || v === undefined || v === '') return null;
  const n = Number(v);
  return Number.isFinite(n) ? n : null;
}

function normalizeReport(raw: any): ReportRow {
  console.debug('[normalizeReport] raw =', raw);
  const r: ReportRow = {
    user_id: String(raw?.user_id ?? ''),
    full_name: String(raw?.full_name ?? ''),
    email: String(raw?.email ?? ''),
    segment: raw?.segment ?? null,
    product_model: raw?.product_model ?? null,
    last_ordered_at: raw?.last_ordered_at ?? null,
    active_prosthesis: toNum(raw?.active_prosthesis),
    fittings_count_30d: toNum(raw?.fittings_count_30d),
    tune_sessions_90d: toNum(raw?.tune_sessions_90d),
    last_tune_ts: raw?.last_tune_ts ?? null,
    events_cnt_24h: toNum(raw?.events_cnt_24h),
    latency_p95_24h: toNum(raw?.latency_p95_24h),
    signal_quality_avg_24h: toNum(raw?.signal_quality_avg_24h),
    battery_avg_soc_24h: toNum(raw?.battery_avg_soc_24h),
    realtime_enabled_share: toNum(raw?.realtime_enabled_share),
    last_fw_version: raw?.last_fw_version ?? null,
    last_event_ts: raw?.last_event_ts ?? null,
  };
  console.debug('[normalizeReport] result =', r);
  return r;
}

const ReportPage: React.FC = () => {
  const [loading, setLoading] = useState(false);
  const [report, setReport] = useState<ReportRow | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [sessionId, setSessionId] = useState<string | null>(null);
  const [meta, setMeta] = useState<ReportMeta | null>(null);

  useEffect(() => {
    // helper для ручного прогона из DevTools
    (window as any).debugFetchReport = () => downloadReport();
    console.info('[ReportPage] mounted. API_BASE =', API_BASE);
    return () => console.info('[ReportPage] unmounted');
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const loginRedirect = () => {
    console.info('[loginRedirect] →', `${API_BASE}/auth/login`);
    window.location.href = `${API_BASE}/auth/login`;
  };

  const logout = async () => {
    console.group('[logout]');
    try {
      console.info('POST', `${API_BASE}/auth/logout`);
      const resp = await fetch(`${API_BASE}/auth/logout`, { method: 'POST', credentials: 'include' });
      console.info('status =', resp.status);
    } catch (e) {
      console.error('[logout] error:', e);
    } finally {
      setReport(null);
      setSessionId(null);
      setMeta(null);
      console.groupEnd();
    }
  };

  const downloadReport = async () => {
    const t0 = performance.now();
    console.groupCollapsed('[downloadReport] start');
    setLoading(true);
    setError(null);
    setReport(null);
    setMeta(null);

    try {
      const metaUrl = `${API_BASE}/reports`;
      console.info('[step1] GET meta:', metaUrl, '(with credentials)');
      const res = await fetch(metaUrl, { credentials: 'include' });

      console.info('[step1] status =', res.status);
      console.debug('[step1] headers =', Object.fromEntries(res.headers.entries()));

      if (res.status === 401) { setError('Unauthorized: please log in'); console.warn('[step1] unauthorized'); return; }
      if (res.status === 404) { setError('Report not found'); console.warn('[step1] 404 not found'); return; }
      if (!res.ok) {
        const body = await res.text().catch(() => '');
        throw new Error(`Meta request failed: ${res.status}; body: ${body.slice(0, 200)}`);
      }

      const sid = res.headers.get('X-Session-Id');
      if (sid) { setSessionId(sid); console.info('[step1] X-Session-Id =', sid); }
      const metaObj = (await res.json()) as ReportMeta;
      console.info('[step1] meta =', metaObj);
      setMeta(metaObj);

      // 2) CDN fetch
      console.info('[step2] GET CDN url:', metaObj.url);
      const r = await fetch(metaObj.url, { method: 'GET', mode: 'cors', credentials: 'omit' });

      console.info('[step2] status =', r.status);
      console.debug('[step2] headers =', Object.fromEntries(r.headers.entries()));
      const ct = r.headers.get('content-type') || '';
      console.info('[step2] content-type =', ct);

      if (!r.ok) {
        const body = await r.text().catch(() => '');
        throw new Error(`CDN fetch failed: ${r.status}; body: ${body.slice(0, 200)}`);
      }
      if (!ct.includes('application/json')) {
        const body = await r.text().catch(() => '');
        throw new Error(`Unexpected content-type: ${ct}; body: ${body.slice(0, 200)}`);
      }

      const raw = await r.json();
      console.debug('[step2] raw json =', raw);

      const data = normalizeReport(raw);
      setReport(data);
      console.info('[step2] report set');
    } catch (e: any) {
      console.error('[downloadReport] error:', e);
      setError(e?.message || 'Error');
    } finally {
      setLoading(false);
      const dt = (performance.now() - t0).toFixed(1);
      console.info('[downloadReport] finished in', dt, 'ms');
      console.groupEnd();
    }
  };

  return (
    <div style={{ display:'flex', minHeight:'100vh', alignItems:'center', justifyContent:'center', background:'#f5f5f5' }}>
      <div style={{ background:'#fff', padding:24, borderRadius:12, boxShadow:'0 8px 24px rgba(0,0,0,.08)', width:720 }}>
        <h1 style={{ fontSize:22, marginBottom:16 }}>Usage Reports</h1>

        <div style={{ display:'flex', gap:8, marginBottom:16 }}>
          <button onClick={loginRedirect} style={{ padding:'8px 12px', borderRadius:8, background:'#2563eb', color:'#fff' }}>Войти через Keycloak</button>
          <button onClick={logout} style={{ padding:'8px 12px', borderRadius:8, background:'#e5e7eb' }}>Выйти</button>
          <button onClick={downloadReport} disabled={loading} style={{ padding:'8px 12px', borderRadius:8, background:'#2563eb', color:'#fff' }}>
            {loading ? 'Loading…' : 'Получить отчёт (new ver)'}
          </button>
        </div>

        {sessionId && (
          <div style={{ marginTop:12, padding:12, background:'#ecfdf5', color:'#065f46', borderRadius:8 }}>
            Session rotated. New session id: <code>{sessionId}</code>
          </div>
        )}

        {meta && (
          <div style={{ marginTop:12, display:'flex', gap:8, flexWrap:'wrap' }}>
            <span style={{ background:'#eef2ff', color:'#3730a3', padding:'6px 10px', borderRadius:8, fontSize:12 }}>
              {meta.cached ? 'CDN: cache HIT' : 'CDN: cache MISS'}
            </span>
            <span style={{ background:'#f1f5f9', color:'#0f172a', padding:'6px 10px', borderRadius:8, fontSize:12 }}>
              Version: <code>{meta.version}</code>
            </span>
            <a href={meta.url} target="_blank" rel="noreferrer" style={{ fontSize:12 }}>open JSON</a>
          </div>
        )}

        {error && (
          <div style={{ marginTop:12, padding:12, background:'#fee2e2', color:'#b91c1c', borderRadius:8 }}>
            {error}
          </div>
        )}

        {report && (
          <div style={{ marginTop:16, padding:16, background:'#f9fafb', borderRadius:10, border:'1px solid #eee' }}>
            <div style={{ fontWeight:600, marginBottom:4 }}>{report.full_name || report.user_id} ({report.user_id})</div>
            <div style={{ color:'#374151', marginBottom:12 }}>{report.email} · сегмент: {report.segment ?? '—'}</div>
            <div style={{ display:'grid', gridTemplateColumns:'repeat(2, minmax(0,1fr))', gap:10 }}>
              <Info label="Модель протеза" value={report.product_model} />
              <Info label="Активный протез" value={report.active_prosthesis ? 'да' : 'нет'} />
              <Info label="Последний заказ" value={report.last_ordered_at ?? '—'} />
              <Info label="Подгонки 30д" value={String(report.fittings_count_30d ?? 0)} />
              <Info label="Донастройки 90д" value={String(report.tune_sessions_90d ?? 0)} />
              <Info label="Событий 24ч" value={String(report.events_cnt_24h ?? 0)} />
              <Info label="p95 задержки (мс)" value={fmtNum(report.latency_p95_24h)} />
              <Info label="Качество сигнала" value={fmtNum(report.signal_quality_avg_24h)} />
              <Info label="Средний SOC" value={fmtNum(report.battery_avg_soc_24h)} />
              <Info label="Realtime (доля)" value={fmtNum(report.realtime_enabled_share)} />
              <Info label="FW версия" value={report.last_fw_version ?? '—'} />
              <Info label="Последнее событие" value={report.last_event_ts ?? '—'} />
            </div>
          </div>
        )}
      </div>
    </div>
  );
};

const Info: React.FC<{label:string; value:any}> = ({ label, value }) => (
  <div style={{ background:'#fff', padding:12, borderRadius:8, border:'1px solid #e5e7eb' }}>
    <div style={{ fontSize:12, color:'#6b7280' }}>{label}</div>
    <div style={{ marginTop:4 }}>{value ?? '—'}</div>
  </div>
);

function fmtNum(v: number | null | undefined) {
  if (v == null) return '—';
  const n = Number(v);
  return Number.isFinite(n) ? n.toFixed(2) : '—';
}

export default ReportPage;
