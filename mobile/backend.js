/* GitLab MR – bản điện thoại (PWA). Thay phần C# của bản desktop cho tab GitLab: gọi thẳng GitLab API từ trình duyệt
   (GitLab cho phép CORS ở /api/v4). Cấu hình + token lưu trong localStorage của máy, không gửi đi đâu khác.
   Giao diện dùng lại nguyên ui.html: scripts/build-mobile.js đổi window.external -> window.GLMR trên bản sao. */
(() => {
  'use strict';
  const MAX_PAR = 4, MAX_ROUNDS = 12, POLL_MS = 5000, NO_PIPE_MS = 10 * 60e3, PIPE_MAX_MS = 3 * 3600e3;
  const DONE = new Set(['success', 'failed', 'canceled', 'skipped']);
  const PENDING = new Set(['unchecked', 'checking', 'preparing', 'approvals_syncing', 'cannot_be_merged_recheck']);
  const DEF_EXCLUDE = ['/libraries/', '/peoplex-catalog', '/peoplex.cform', '/peoplex.corebiz', '/peoplex-entitysync',
    '/peoplex.http', '/peoplex-security', '/peoplex-workflow', '/peoplex.xreport'];

  // ------------------------------------------------------------------ lưu trữ
  const ls = {
    get(k, d) { try { const v = localStorage.getItem('glmr.' + k); return v ? JSON.parse(v) : d; } catch { return d; } },
    set(k, v) { try { localStorage.setItem('glmr.' + k, JSON.stringify(v)); } catch { } },
    del(k) { try { localStorage.removeItem('glmr.' + k); } catch { } },
  };
  const uid = () => Math.random().toString(16).slice(2, 10);
  const newWs = (name, from) => ({ id: uid(), name, kind: 'gitlab', sources: [], token: '', ignoreSsl: false, readOnly: false,
    source: from?.source || '', target: from?.target || '', branchBase: '', branchName: '', mode: 'mr', selected: [], favorites: [] });
  const cfg = ls.get('cfg', null) || {
    workspaces: [newWs('Workspace 1')], active: '', title: "Merge branch '{source}' into '{target}'",
    merge: false, autoMerge: false, removeSource: false, squash: false,
    branches: ['develop', 'pre-uat', 'uat', 'staging', 'master', 'main'], exclude: DEF_EXCLUDE, cacheHours: 12,
  };
  if (!cfg.workspaces.length) cfg.workspaces.push(newWs('Workspace 1'));
  const save = () => ls.set('cfg', cfg);
  let ws = cfg.workspaces.find(w => w.id === cfg.active) || cfg.workspaces[0];
  const states = {};   // wsId -> { projects: Map, ordered, host, user, hidden, connected, fromCache, loadedAt, branches }
  const St = w => states[w.id] || (states[w.id] = { projects: new Map(), ordered: [], connected: false });

  // ------------------------------------------------------------------ cầu nối với ui.html
  let listener = null, abort = null;
  const out = d => { const s = JSON.stringify(d); setTimeout(() => listener?.(s), 0); };
  const now = () => new Date();
  const hhmmss = () => now().toTimeString().slice(0, 8);
  const log = (text, kind = 'info') => out({ type: 'log', kind, text, time: hhmmss() });
  class GlErr extends Error { constructor(m, status) { super(m); this.status = status; } }
  const desc = e => e?.name === 'AbortError' ? 'Đã dừng' : e instanceof GlErr ? e.message
    : e instanceof TypeError ? 'Không gọi được GitLab – đã bật VPN chưa? (' + e.message + ')' : (e?.message || String(e));

  window.GLMR = {
    sendMessage(raw) { let m; try { m = JSON.parse(raw); } catch { return; } handle(m).catch(e => out({ type: 'error', text: desc(e) })); },
    receiveMessage(fn) { listener = fn; },
  };

  // ------------------------------------------------------------------ GitLab API
  function parseRef(input) {
    input = (input || '').trim();
    if (!input) throw new GlErr('Chưa nhập URL project.');
    if (/^git@/i.test(input) && input.includes(':')) { const r = input.slice(4), c = r.indexOf(':'); input = `https://${r.slice(0, c)}/${r.slice(c + 1)}`; }
    let u; try { u = new URL(input); } catch { throw new GlErr('URL không hợp lệ. Ví dụ: https://gitlab.company.com/group/project'); }
    let scheme = u.protocol.replace(':', ''), auth = u.host;
    if (scheme === 'ssh') { scheme = 'https'; auth = u.hostname; }
    else if (scheme !== 'http' && scheme !== 'https') throw new GlErr('URL phải bắt đầu bằng http:// hoặc https://');
    let p = decodeURIComponent(u.pathname).replace(/^\/+|\/+$/g, '');
    const dash = p.indexOf('/-/'); if (dash >= 0) p = p.slice(0, dash);
    p = p.replace(/\.git$/i, '').replace(/^\/+|\/+$/g, '');
    if (!p) throw new GlErr('URL thiếu group/project. Ví dụ: https://gitlab.company.com/my-group');
    if (/^groups\//i.test(p)) p = p.slice(7);
    return { base: `${scheme}://${auth}`, host: auth.toLowerCase(), path: p };
  }
  const E = encodeURIComponent;

  function client(w, token) {
    const r = parseRef(w.sources[0]);
    token = token || w.token;
    if (!token) throw new GlErr('Chưa có token cho workspace này — bấm ⚙ để nhập.');
    const api = async (method, path, body, signal) => {
      const res = await fetch(`${r.base}/api/v4/${path}`, {
        method, signal, headers: { 'PRIVATE-TOKEN': token, Accept: 'application/json', ...(body ? { 'Content-Type': 'application/json' } : {}) },
        body: body ? JSON.stringify(body) : undefined,
      });
      const text = await res.text();
      if (!res.ok) throw new GlErr(errText(res.status, text), res.status);
      try { return JSON.parse(text); } catch { throw new GlErr('Phản hồi không phải JSON. URL có đúng là GitLab không?'); }
    };
    const pages = async (path, max, signal) => {
      const all = [];
      for (let p = 1; p <= max; p++) { const b = await api('GET', `${path}${path.includes('?') ? '&' : '?'}per_page=100&page=${p}`, null, signal); all.push(...b); if (b.length < 100) break; }
      return all;
    };
    const exists = async (pid, br, s) => { try { await api('GET', `projects/${pid}/repository/branches/${E(br)}`, null, s); return true; } catch (e) { if (e.status === 404) return false; throw e; } };
    return {
      ref: r, api,
      user: s => api('GET', 'user', null, s),
      scopes: async s => { try { return (await api('GET', 'personal_access_tokens/self', null, s)).scopes || null; } catch { return null; } },
      group: (path, s) => api('GET', `groups/${E(path)}`, null, s),
      groupProjects: (id, s) => pages(`groups/${id}/projects?include_subgroups=true&archived=false&with_shared=false&simple=true&order_by=path&sort=asc`, 100, s),
      project: (path, s) => api('GET', `projects/${E(path)}`, null, s),
      projectsUnder: async (ns, s) => {
        const prefix = ns.replace(/^\/+|\/+$/g, '') + '/', last = ns.split('/').filter(Boolean).pop() || '';
        const search = last.length >= 3 ? `&search_namespaces=true&search=${E(last)}` : '';
        return (await pages(`projects?min_access_level=30&simple=true&archived=false&order_by=path&sort=asc${search}`, 100, s))
          .filter(p => p.path_with_namespace.toLowerCase().startsWith(prefix.toLowerCase()));
      },
      branches: (pid, s) => pages(`projects/${pid}/repository/branches`, 50, s),
      exists,
      createBranch: (pid, name, from, s) => api('POST', `projects/${pid}/repository/branches?branch=${E(name)}&ref=${E(from)}`, null, s),
      compare: (pid, from, to, s) => api('GET', `projects/${pid}/repository/compare?from=${E(from)}&to=${E(to)}`, null, s),
      openMr: async (pid, src, tgt, s) => (await api('GET', `projects/${pid}/merge_requests?state=opened&source_branch=${E(src)}&target_branch=${E(tgt)}`, null, s))[0] || null,
      createMr: (pid, b, s) => api('POST', `projects/${pid}/merge_requests`, b, s),
      mr: (pid, iid, s) => api('GET', `projects/${pid}/merge_requests/${iid}`, null, s),
      merge: (pid, iid, b, s) => api('PUT', `projects/${pid}/merge_requests/${iid}/merge`, b, s),
      pipeline: (pid, id, s) => api('GET', `projects/${pid}/pipelines/${id}`, null, s),
      pipelinesBySha: (pid, sha, s) => api('GET', `projects/${pid}/pipelines?sha=${E(sha)}&order_by=id&sort=desc&per_page=5`, null, s),
      pipelinesByRef: (pid, ref, s) => api('GET', `projects/${pid}/pipelines?ref=${E(ref)}&order_by=id&sort=desc&per_page=10`, null, s),
      createPipeline: (pid, ref, s) => api('POST', `projects/${pid}/pipeline`, { ref }, s),
      cancelPipeline: (pid, id, s) => api('POST', `projects/${pid}/pipelines/${id}/cancel`, null, s),
      retryPipeline: (pid, id, s) => api('POST', `projects/${pid}/pipelines/${id}/retry`, null, s),
      retryJob: (pid, id, s) => api('POST', `projects/${pid}/jobs/${id}/retry`, null, s),
      playJob: (pid, id, s) => api('POST', `projects/${pid}/jobs/${id}/play`, null, s),
      jobs: async (pid, id, s) => {
        const jobs = await api('GET', `projects/${pid}/pipelines/${id}/jobs?per_page=100`, null, s);
        try { for (const b of await api('GET', `projects/${pid}/pipelines/${id}/bridges?per_page=100`, null, s)) jobs.push({ ...b, bridge: true }); } catch { }
        return jobs;
      },
    };
  }
  function errText(code, body) {
    let detail = '';
    try { const j = JSON.parse(body); detail = flat(j.message ?? j.error ?? j) + (j.error_description ? ` – ${j.error_description}` : ''); } catch { detail = (body || '').slice(0, 200); }
    if (code === 401 && /invalid_token/.test(detail)) return `Token hết hạn / đã bị thu hồi / dán nhầm token cũ – tạo token mới trong GitLab (Preferences → Access tokens, scope api). GitLab: ${detail}`;
    const hint = { 401: 'Token không hợp lệ hoặc đã hết hạn.', 403: "Token không đủ quyền (cần scope 'api', role Developer trở lên).",
      404: 'Không tìm thấy. Sai URL project/branch, hoặc token không có quyền xem project.', 409: 'Xung đột.' }[code] || `HTTP ${code}.`;
    return detail ? `${hint} GitLab: ${detail}` : hint;
  }
  const flat = v => typeof v === 'string' ? v : Array.isArray(v) ? v.map(flat).join('; ')
    : v && typeof v === 'object' ? Object.entries(v).map(([k, x]) => k === 'base' ? flat(x) : `${k}: ${flat(x)}`).join('; ') : String(v ?? '');

  /** Chạy song song tối đa n việc. */
  async function pool(items, n, fn) {
    let i = 0; const res = new Array(items.length);
    await Promise.all(Array.from({ length: Math.min(n, items.length) }, async () => { while (i < items.length) { const k = i++; res[k] = await fn(items[k], k); } }));
    return res;
  }
  const sleep = (ms, s) => new Promise((ok, no) => { const t = setTimeout(ok, ms); s?.addEventListener('abort', () => { clearTimeout(t); no(new DOMException('', 'AbortError')); }); });

  // ------------------------------------------------------------------ workspace
  const hostOf = w => { try { return parseRef(w.sources[0]).host; } catch { return ''; } };
  const sendWsList = () => out({ type: 'wsList', active: ws.id, items: cfg.workspaces.map(w => { const h = hostOf(w); return { id: w.id, name: w.name, kind: 'gitlab', host: h, shortHost: '', connected: St(w).connected, auto: false }; }) });
  const isExcluded = p => (cfg.exclude || []).some(x => x && (p + '/').toLowerCase().includes(x.toLowerCase()));
  function commonNs(paths) {
    let c = null;
    for (const p of paths) { const s = p.split('/').slice(0, -1); if (!c) { c = s; continue; } let n = 0; while (n < c.length && n < s.length && c[n].toLowerCase() === s[n].toLowerCase()) n++; c = c.slice(0, n); }
    return c?.length ? c.join('/') + '/' : '';
  }
  function connectedPayload(w, st) {
    const favs = new Set(w.favorites.map(x => x.toLowerCase())), tick = new Set(w.selected.map(x => x.toLowerCase()));
    const prefix = commonNs(st.ordered.map(p => p.path));
    return { type: 'connected', wsId: w.id, readOnly: !!w.readOnly, host: st.host, user: st.user, hidden: st.hidden || 0, fromCache: !!st.fromCache, loadedAt: st.loadedAt,
      projects: st.ordered.map(p => { const rel = p.path.slice(prefix.length), cut = rel.lastIndexOf('/');
        return { id: p.id, path: p.path, ns: cut >= 0 ? rel.slice(0, cut + 1) : '', name: cut >= 0 ? rel.slice(cut + 1) : rel, defaultBranch: p.defaultBranch, webUrl: p.webUrl,
          fav: favs.has(p.path.toLowerCase()), selected: st.ordered.length === 1 || tick.has(p.path.toLowerCase()) }; }) };
  }
  const branchesPayload = b => ({ type: 'remoteBranches', total: b.total, at: b.at, items: b.items });
  const saveCache = (w, st) => ls.set('cache.' + w.id, { at: st.loadedAt, host: st.host, user: st.user, hidden: st.hidden, projects: st.ordered, branches: st.branches });
  function loadCache(w, st) {
    const c = ls.get('cache.' + w.id, null);
    if (!c?.projects?.length) return false;
    Object.assign(st, { ordered: c.projects, projects: new Map(c.projects.map(p => [p.id, p])), host: c.host, user: c.user, hidden: c.hidden, branches: c.branches, loadedAt: c.at, connected: true, fromCache: true });
    return true;
  }

  async function guard(fn) {
    if (abort) return;
    const ac = new AbortController(); abort = ac;
    const t = setTimeout(() => ac.abort(), 30 * 60e3);
    out({ type: 'busy', value: true });
    try { await fn(ac.signal); }
    catch (e) { const text = e?.name === 'AbortError' ? 'Đã dừng / hết thời gian chờ.' : desc(e); log(text, 'error'); out({ type: 'error', text }); }
    finally { clearTimeout(t); abort = null; out({ type: 'busy', value: false }); }
  }

  async function switchTo(id) {
    ws = cfg.workspaces.find(w => w.id === id) || cfg.workspaces[0];
    cfg.active = ws.id; save();
    sendWsList();
    out({ type: 'wsInfo', id: ws.id, name: ws.name, sources: ws.sources, ignoreSsl: ws.ignoreSsl, hasToken: !!ws.token, source: ws.source, target: ws.target,
      branchBase: ws.branchBase, branchName: ws.branchName, mode: ws.mode, kind: 'gitlab', username: null, auto: {} });
    sendPipes(ws.id);
    const st = St(ws);
    if (!st.connected) loadCache(ws, st);
    const can = !!ws.token && ws.sources.length > 0;
    if (st.connected) {
      out(connectedPayload(ws, st));
      if (st.branches) out(branchesPayload(st.branches));
      if (can && st.fromCache && cfg.cacheHours > 0 && Date.now() - new Date(st.loadedAt).getTime() > cfg.cacheHours * 3600e3) {
        log(`[${ws.name}] Cache cũ, đang làm mới…`);
        await guard(s => connect({ name: ws.name, urls: ws.sources.join('\n'), token: '' }, s));
      }
    } else if (can) await guard(s => connect({ name: ws.name, urls: ws.sources.join('\n'), token: '' }, s));
  }

  async function connect(m, signal) {
    const w = ws, st = St(w);
    const lines = [...new Set((m.urls || '').split('\n').map(x => x.trim()).filter(x => x && !x.startsWith('#')))];
    if (!lines.length) throw new GlErr('Nhập ít nhất 1 URL group hoặc repo.');
    if ((m.kind || 'gitlab') === 'gerrit') throw new GlErr('Bản điện thoại chỉ hỗ trợ GitLab (Gerrit không cho trình duyệt gọi thẳng). Dùng Gerrit trên bản máy tính.');
    const refs = lines.map(l => { try { return parseRef(l); } catch (e) { throw new GlErr(`${l}: ${e.message}`); } });
    const other = refs.find(r => r.host !== refs[0].host);
    if (other) throw new GlErr(`Trong 1 workspace mọi URL phải cùng GitLab (${refs[0].host}). Khác host → tạo workspace mới (+).`);
    // Dán trên điện thoại hay dính khoảng trắng / xuống dòng / ký tự ẩn (zero-width): token GitLab không bao giờ có các ký tự này
    const token = (m.token || '').replace(/[\s​-‍⁠﻿]/g, '') || w.token;
    if (!token) throw new GlErr('Chưa nhập access token cho workspace này.');
    const gl = client({ sources: lines }, token);
    log(`[${m.name || w.name}] Kết nối GitLab ${refs[0].base} …`);
    const user = await gl.user(signal);
    const scopes = await gl.scopes(signal);
    const ro = !!scopes?.length && !scopes.includes('api');
    if (ro) log(`[${w.name}] Token chỉ đọc (${scopes.join(', ')}): ẩn các nút tạo MR / merge / pipeline.`, 'warn');
    const all = new Map(); let hidden = 0;
    for (const r of refs) {
      let list, single = false;
      try { list = await gl.groupProjects((await gl.group(r.path, signal)).id, signal); }
      catch (e) {
        if (e.status !== 404) throw e;
        try { list = [await gl.project(r.path, signal)]; single = true; }
        catch (e2) {
          if (e2.status !== 404) throw e2;
          list = await gl.projectsUnder(r.path, signal);
          if (!list.length) throw new GlErr(`Không tìm thấy '${r.path}', hoặc bạn không có quyền Developer ở project nào bên trong.`);
        }
      }
      if (!single) { hidden += list.filter(p => isExcluded(p.path_with_namespace)).length; list = list.filter(p => !isExcluded(p.path_with_namespace)); }
      for (const p of list) all.set(p.id, { id: p.id, name: p.name, path: p.path_with_namespace, webUrl: p.web_url, defaultBranch: p.default_branch });
      log(`${r.path}: ${list.length} project`);
    }
    const projects = [...all.values()].sort((a, b) => a.path.toLowerCase().localeCompare(b.path.toLowerCase()));
    w.name = m.name || (w.name.startsWith('Workspace') ? refs[0].path.split('/').pop() : w.name);
    w.sources = lines; w.ignoreSsl = !!m.ignoreSsl; w.readOnly = ro; w.token = token; save();
    Object.assign(st, { ordered: projects, projects: new Map(projects.map(p => [p.id, p])), host: refs[0].host, user: user.username, hidden, connected: true, fromCache: false, loadedAt: now().toISOString() });
    saveCache(w, st);
    sendWsList();
    out(connectedPayload(w, st));
    if (st.branches) out(branchesPayload(st.branches));
    log(`[${w.name}] @${user.username} · ${projects.length} project` + (hidden ? ` (ẩn ${hidden})` : ''), 'success');
    const tick = new Set(w.selected.map(x => x.toLowerCase()));
    const ids = projects.filter(p => tick.has(p.path.toLowerCase())).map(p => p.id);
    if (ids.length) await loadBranches(ids, signal);
  }

  async function loadBranches(ids, signal) {
    const st = St(ws); if (!st.projects.size) return;
    const gl = client(ws);
    let list = ids.filter(id => st.projects.has(id)).map(id => st.projects.get(id));
    if (!list.length) list = [...st.projects.values()];
    out({ type: 'branchesLoading' });
    const counts = new Map();
    await pool(list, 6, async p => {
      try { for (const b of await gl.branches(p.id, signal)) counts.set(b.name, (counts.get(b.name) || 0) + 1); }
      catch (e) { if (e.name === 'AbortError') throw e; log(`[${p.path}] Không lấy được branch: ${desc(e)}`, 'warn'); }
    });
    st.branches = { total: list.length, at: now().toISOString(),
      items: [...counts].sort((a, b) => b[1] - a[1] || a[0].toLowerCase().localeCompare(b[0].toLowerCase())).map(([name, count]) => ({ name, count })) };
    saveCache(ws, st);
    out(branchesPayload(st.branches));
    log(`Đã tải ${counts.size} branch từ ${list.length} project`);
  }

  function remember(b) { cfg.branches = [b, ...cfg.branches.filter(x => x !== b)].slice(0, 30); }
  function applyOptions(m) {
    ws.source = (m.source || '').trim(); ws.target = (m.target || '').trim(); ws.branchBase = (m.base || '').trim(); ws.branchName = (m.name || '').trim();
    ws.mode = m.mode === 'branch' ? 'branch' : 'mr';
    if ((m.title || '').trim()) cfg.title = m.title.trim();
    cfg.merge = !!m.merge; cfg.autoMerge = !!m.autoMerge; cfg.removeSource = !!m.removeSource; cfg.squash = !!m.squash;
    save();
  }
  function validName(n) {
    if (!n) return 'Nhập tên branch mới.';
    if (/\s/.test(n)) return 'Tên branch không được có khoảng trắng.';
    if (/^\/|\/$|\.$|\.\.|\/\/|\.lock$|[~^:?*[\\]|@\{/.test(n)) return `Tên branch '${n}' không hợp lệ.`;
    return null;
  }

  // ------------------------------------------------------------------ tạo branch / MR (giống MrWorkflow.cs)
  const R = (outcome, text, url) => ({ outcome, text, url });
  const good = r => ['Ready', 'Created', 'Merged', 'AutoMerge', 'BranchCreated', 'PipelineCreated'].includes(r.outcome);
  const branchUrl = (p, b) => `${p.webUrl.replace(/\/$/, '')}/-/tree/${E(b).replace(/%2F/g, '/')}`;

  async function branchCheck(gl, p, base, name, s) {
    const [hasBase, hasNew] = await Promise.all([gl.exists(p.id, base, s), gl.exists(p.id, name, s)]);
    if (!hasBase) return R('MissingBranch', `Thiếu branch gốc '${base}'`);
    if (hasNew) return R('BranchExists', `Đã có '${name}'`, branchUrl(p, name));
    return R('Ready', `Sẵn sàng tạo từ '${base}'`);
  }
  async function branchCreate(gl, p, base, name, plog, s) {
    const c = await branchCheck(gl, p, base, name, s);
    if (c.outcome !== 'Ready') { plog(c.text + ', bỏ qua.', 'warn'); return c; }
    const b = await gl.createBranch(p.id, name, base, s);
    const url = b.web_url || branchUrl(p, name);
    plog(`Đã tạo branch '${name}' từ '${base}': ${url}`, 'success');
    return R('BranchCreated', `Đã tạo '${name}'`, url);
  }
  async function missing(gl, p, a, b, s) { const [x, y] = await Promise.all([gl.exists(p.id, a, s), gl.exists(p.id, b, s)]); return !x ? a : !y ? b : null; }

  async function mrCheck(gl, p, src, tgt, s) {
    const miss = await missing(gl, p, src, tgt, s);
    if (miss) return R('MissingBranch', `Thiếu branch '${miss}'`);
    const [cmp, open] = await Promise.all([gl.compare(p.id, tgt, src, s), gl.openMr(p.id, src, tgt, s)]);
    const n = cmp.commits.length;
    if (!n) return R('NoChanges', 'Không có commit mới');
    let clash = [], clean = null;
    if (open?.has_conflicts || open?.detailed_merge_status === 'conflict') clash = ['xem MR'];
    else if (open?.detailed_merge_status === 'mergeable') clean = true;
    else {
      try {
        const back = await gl.compare(p.id, src, tgt, s);
        if (!back.commits.length) clean = true;
        else { const mine = new Set(cmp.diffs.map(d => d.new_path)); clash = [...new Set(back.diffs.map(d => d.new_path).filter(x => mine.has(x)))].slice(0, 4); clean = !clash.length; }
      } catch (e) { if (e.name === 'AbortError') throw e; }
    }
    if (clash.length) return R('Conflict', `Có thể conflict: cùng sửa ${clash.join(', ')} (${n} commit)`, open?.web_url);
    const ok = clean ? ' · không conflict' : '';
    if (open) return R('AlreadyOpen', `Đã có MR !${open.iid} đang mở (${n} commit${ok})`, open.web_url);
    return R('Ready', `✓ Sẵn sàng — ${n} commit${ok}`);
  }
  function effStatus(mr) {
    if ((mr.state || '').toLowerCase() !== 'opened') return 'not_open';
    if (mr.detailed_merge_status) return mr.detailed_merge_status;
    if (mr.has_conflicts) return 'conflict';
    return { can_be_merged: 'mergeable', cannot_be_merged: 'conflict' }[mr.merge_status] || mr.merge_status || 'unchecked';
  }
  const EXPLAIN = { conflict: 'Có conflict, cần resolve tay.', need_rebase: 'Cần rebase source branch (project bật fast-forward merge).', not_approved: 'Chưa đủ số approve.',
    requested_changes: 'Reviewer đang yêu cầu sửa.', draft_status: 'MR đang ở trạng thái Draft.', discussions_not_resolved: 'Còn thread chưa resolve.',
    ci_must_pass: 'Project yêu cầu pipeline pass trước khi merge.', ci_still_running: 'Pipeline đang chạy.', blocked_status: 'Bị chặn bởi MR khác.',
    merge_request_blocked: 'Bị chặn bởi MR khác.', not_open: 'MR không còn mở.', broken_status: 'Source branch lỗi.', external_status_checks: 'External status checks chưa pass.',
    jira_association_missing: 'Thiếu Jira issue key.', policies_denied: 'Vi phạm merge/security policy.', security_policy_violations: 'Vi phạm merge/security policy.',
    locked_paths: 'Có file/path đang bị lock.', locked_lfs_files: 'Có file/path đang bị lock.', title_regex: 'Title không khớp regex của project.',
    unchecked: 'GitLab chưa kiểm tra xong (timeout).', checking: 'GitLab chưa kiểm tra xong (timeout).', preparing: 'GitLab chưa kiểm tra xong (timeout).' };
  const explain = s => EXPLAIN[s] || `Trạng thái '${s}'.`;

  async function mrRun(gl, p, o, plog, s) {
    const miss = await missing(gl, p, o.source, o.target, s);
    if (miss) { plog(`Thiếu branch '${miss}', bỏ qua.`, 'warn'); return R('MissingBranch', `Thiếu branch '${miss}'`); }
    const cmp = await gl.compare(p.id, o.target, o.source, s), n = cmp.commits.length;
    if (!n) { plog('Không có commit mới, không tạo MR.', 'warn'); return R('NoChanges', 'Không có commit mới'); }
    plog(`${n} commit:`);
    for (const c of cmp.commits.slice(-5)) plog(`   ${c.short_id || String(c.id || "").slice(0, 8)}  ${c.title}  (${c.author_name})`);
    if (n > 5) plog(`   ... và ${n - 5} commit khác`);
    let mr = await gl.openMr(p.id, o.source, o.target, s);
    const reused = !!mr;
    if (mr) plog(`Đã có MR đang mở !${mr.iid}, dùng lại: ${mr.web_url}`, 'warn');
    else {
      const title = o.title.replaceAll('{source}', o.source).replaceAll('{target}', o.target).replaceAll('{project}', p.name);
      mr = await gl.createMr(p.id, { source_branch: o.source, target_branch: o.target, title, description: o.description, remove_source_branch: o.removeSource, squash: o.squash }, s);
      plog(`Đã tạo MR !${mr.iid}: ${mr.web_url}`, 'success');
    }
    if (!o.merge) return reused ? R('AlreadyOpen', `MR !${mr.iid} đã có sẵn`, mr.web_url) : R('Created', `Đã tạo MR !${mr.iid} (${n} commit)`, mr.web_url);
    const deadline = Date.now() + 90e3;
    while (true) { mr = await gl.mr(p.id, mr.iid, s); if (!PENDING.has(effStatus(mr)) || Date.now() > deadline) break; await sleep(2000, s); }
    const st = effStatus(mr);
    let whenPipe;
    if (st === 'mergeable') whenPipe = false;
    else if (st === 'ci_must_pass' || st === 'ci_still_running') {
      if (!o.autoMerge) { plog(`Chưa merge: ${explain(st)} ${mr.web_url}`, 'warn'); return R('NotMerged', `!${mr.iid} chưa merge: ${explain(st)}`, mr.web_url); }
      whenPipe = true;
    } else { plog(`Không merge được: ${explain(st)} ${mr.web_url}`, 'warn'); return R('NotMerged', `!${mr.iid} không merge được: ${explain(st)}`, mr.web_url); }
    try {
      const body = { should_remove_source_branch: o.removeSource, squash: o.squash };
      if (mr.sha) body.sha = mr.sha;
      if (whenPipe) { body.merge_when_pipeline_succeeds = true; body.auto_merge = true; }
      const m2 = await gl.merge(p.id, mr.iid, body, s);
      if ((m2.state || '').toLowerCase() === 'merged') { plog(`MERGE THÀNH CÔNG !${m2.iid}: ${m2.web_url}`, 'success'); return R('Merged', `Đã merge !${m2.iid} (${n} commit)`, m2.web_url); }
      if (whenPipe) { plog(`Đã bật auto-merge !${m2.iid}, sẽ tự merge khi pipeline pass. ${m2.web_url}`, 'success'); return R('AutoMerge', `!${m2.iid} auto-merge khi pipeline pass`, m2.web_url); }
      plog(`GitLab nhận lệnh merge, trạng thái: ${m2.state}. ${m2.web_url}`, 'warn');
      return R('NotMerged', `!${m2.iid} trạng thái ${m2.state}`, m2.web_url);
    } catch (e) {
      if (![405, 406, 409, 422, 401, 403].includes(e.status)) throw e;
      const hint = e.status === 409 ? 'Source branch vừa có commit mới (SHA đổi), thử lại.' : [401, 403].includes(e.status) ? 'Không có quyền merge vào branch này (protected branch?).' : 'MR chưa đủ điều kiện merge.';
      plog(`Merge thất bại: ${hint} ${e.message} ${mr.web_url}`, 'error');
      return R('NotMerged', `!${mr.iid} merge lỗi: ${hint}`, mr.web_url);
    }
  }

  async function runBatch(m, s) {
    const st = St(ws);
    if (!st.connected) throw new GlErr('Kết nối trước đã.');
    const gl = client(ws);
    applyOptions(m);
    const dry = !!m.dryRun, br = m.mode === 'branch';
    let src, tgt;
    if (br) {
      src = (m.base || '').trim(); tgt = (m.name || '').trim();
      if (!src) throw new GlErr('Nhập branch gốc (vd: prod).');
      const err = validName(tgt); if (err) throw new GlErr(err);
      if (src === tgt) throw new GlErr('Branch mới phải khác branch gốc.');
    } else {
      src = (m.source || '').trim(); tgt = (m.target || '').trim();
      if (!src || !tgt) throw new GlErr('Nhập branch nguồn và branch đích.');
      if (src === tgt) throw new GlErr('Branch nguồn và đích phải khác nhau.');
    }
    const targets = (m.ids || []).filter(id => st.projects.has(id)).map(id => st.projects.get(id));
    if (!targets.length) throw new GlErr('Chưa chọn project nào.');
    const o = { source: src, target: tgt, title: (m.title || '').trim() || "Merge branch '{source}' into '{target}'", description: m.description || '',
      merge: !!m.merge, autoMerge: !!m.autoMerge, removeSource: !!m.removeSource, squash: !!m.squash };
    remember(tgt); remember(src); save();
    out({ type: 'branches', branches: cfg.branches });
    const mode = br ? (dry ? 'Kiểm tra tạo branch' : 'Tạo branch') : (dry ? 'Kiểm tra' : o.merge ? 'Tạo MR + merge' : 'Tạo MR');
    log(`── [${ws.name}] ${mode}: ${src} → ${tgt} · ${targets.length} project`);
    for (const p of targets) out({ type: 'row', id: p.id, state: 'wait' });
    const results = await pool(targets, MAX_PAR, async p => {
      const plog = (t, k = 'info') => log(`[${p.path}] ${t}`, k);
      let r;
      if (s.aborted) r = R('Failed', 'Đã dừng');
      else {
        out({ type: 'row', id: p.id, state: 'run' });
        try {
          r = br ? (dry ? await branchCheck(gl, p, src, tgt, s) : await branchCreate(gl, p, src, tgt, plog, s))
            : (dry ? await mrCheck(gl, p, src, tgt, s) : await mrRun(gl, p, o, plog, s));
          if (dry) plog(r.text, good(r) ? 'success' : 'info');
        } catch (e) { r = R('Failed', desc(e)); plog(r.text, 'error'); }
      }
      out({ type: 'row', id: p.id, state: 'done', outcome: r.outcome, text: r.text, url: r.url });
      return r;
    });
    if (!dry && !br) watchMrs(targets.map((p, i) => [p, results[i]]), `${o.merge ? 'Merge' : 'MR'} ${src} → ${tgt}`);
    const counts = {}; for (const r of results) counts[r.outcome] = (counts[r.outcome] || 0) + 1;
    out({ type: 'done', dryRun: dry, counts });
    log(`── Xong ${results.length} project: ` + Object.entries(counts).map(([k, v]) => `${k} ${v}`).join(', '), 'success');
  }

  // ------------------------------------------------------------------ panel Pipeline (giống UiPipes.cs, chỉ chạy khi app đang mở)
  const rounds = {};   // wsId -> [round]
  function roundsOf(id) {
    if (rounds[id]) return rounds[id];
    const list = ls.get('pipes.' + id, []);
    for (const it of list.flatMap(r => r.items)) if (it.status === 'creating' || it.status === 'finding') { it.text = 'App closed mid-way – retry'; it.status = 'error'; it.final = true; }
    return rounds[id] = list;
  }
  const savePipes = id => ls.set('pipes.' + id, roundsOf(id));
  const sendPipes = id => out({ type: 'pipeRounds', wsId: id, rounds: roundsOf(id).map(r => ({ id: r.id, title: r.title, at: r.at,
    items: r.items.map(i => ({ id: i.id, path: i.path, kind: i.kind, mrUrl: i.mrUrl, status: i.status, url: i.url, text: i.text, pid: i.pid, ref: i.ref,
      started: i.started, duration: i.duration, final: !!i.final, done: !!i.done, jobs: i.jobs })) })) });
  const flush = id => { savePipes(id); sendPipes(id); };
  function addRound(w, round) {
    const list = roundsOf(w.id);
    list.unshift(round);
    if (list.length > MAX_ROUNDS) list.length = MAX_ROUNDS;
    flush(w.id); wake();
  }
  const item = (p, extra) => ({ id: p.id, path: p.path, kind: 'run', status: 'wait', text: '', since: Date.now(), ...extra });
  function watchMrs(pairs, title) {
    const watch = pairs.filter(([, r]) => r.url && ['Merged', 'AutoMerge', 'Created', 'AlreadyOpen'].includes(r.outcome));
    if (!watch.length) return;
    addRound(ws, { id: uid(), title, at: now().toISOString(), items: watch.map(([p, r]) => item(p, { kind: 'mr', mrUrl: r.url, outcome: r.outcome, text: 'Finding…' })) });
  }
  const effPipe = (status, jobs) => status === 'canceling' && jobs?.length && jobs.every(j => ['success', 'failed', 'canceled', 'skipped', 'manual'].includes(j.st)) ? 'canceled' : status;
  const jobsJson = list => list.sort((a, b) => a.id - b.id).map(j => ({ id: j.id, br: !!j.bridge, s: j.stage, n: j.name, st: j.status, d: j.duration, af: !!j.allow_failure, u: j.web_url }));
  const num = pl => pl.iid ?? pl.id;
  const durOf = (pl, started) => pl.duration ?? (pl.finished_at && started ? (new Date(pl.finished_at) - new Date(started)) / 1000 : null);
  const curStats = () => { const st = St(ws); if (!st.connected) throw new GlErr('Kết nối trước đã.'); return st; };
  function pick(m) {
    const st = curStats(), ref = (m.ref || '').trim();
    const targets = (m.ids || []).filter(id => st.projects.has(id)).map(id => st.projects.get(id));
    if (!targets.length) throw new GlErr('Chưa chọn project nào.');
    return { ref, targets };
  }
  function findItem(m) {
    const r = roundsOf(ws.id).find(x => x.id === m.round);
    const it = r?.items.find(i => i.id === +m.id);
    if (!it) throw new GlErr('Không còn dòng này – mở lại panel.');
    return it;
  }
  const resume = (it, text) => Object.assign(it, { final: false, done: false, since: Date.now(), checked: null, failSince: null, text });

  async function createPipelines(w, items) {
    const gl = client(w);
    await pool(items, MAX_PAR, async it => {
      try {
        if (!await gl.exists(it.id, it.ref)) Object.assign(it, { status: 'error', text: `No branch ${it.ref}`, final: true });
        else {
          const pl = await gl.createPipeline(it.id, it.ref);
          Object.assign(it, { pid: pl.id, status: pl.status, url: pl.web_url, text: `#${num(pl)} · ${pl.ref}`, since: Date.now(), jobs: null });
          log(`[${it.path}] Pipeline #${num(pl)} trên ${it.ref} ${pl.web_url}`, 'success');
        }
      } catch (e) { Object.assign(it, { status: 'error', text: desc(e), final: true }); log(`[${it.path}] Không chạy được pipeline: ${desc(e)}`, 'error'); }
      flush(w.id);
    });
    wake();
  }
  async function importPipelines(w, items, ref, days) {
    const gl = client(w), since = Date.now() - days * 864e5;
    await pool(items, 5, async it => {
      try {
        let pl = (await gl.pipelinesByRef(it.id, ref)).filter(x => new Date(x.created_at || 0).getTime() >= since).sort((a, b) => b.id - a.id)[0];
        if (!pl) { Object.assign(it, { status: 'none', text: `No pipeline (${days}d)`, final: true }); return; }
        pl = await gl.pipeline(it.id, pl.id);
        let jobs = null; try { jobs = jobsJson(await gl.jobs(it.id, pl.id)); } catch { }
        const eff = effPipe(pl.status, jobs), started = pl.started_at || pl.created_at;
        const c = pl.created_at ? new Date(pl.created_at) : null;
        Object.assign(it, { pid: pl.id, status: eff, url: pl.web_url, jobs, started, duration: durOf(pl, started), done: DONE.has(eff), final: DONE.has(eff), since: Date.now(),
          failSince: pl.status === 'failed' ? Date.now() : null,
          text: `#${num(pl)} · ${pl.ref}` + (c ? ` · ${String(c.getDate()).padStart(2, '0')}/${String(c.getMonth() + 1).padStart(2, '0')} ${c.toTimeString().slice(0, 5)}` : '') });
      } catch (e) { Object.assign(it, { status: 'error', text: desc(e), final: true }); log(`[${it.path}] Không lấy được pipeline của ${ref}: ${desc(e)}`, 'warn'); }
    });
    flush(w.id); wake();
  }
  const mrIid = url => { const m = /\/merge_requests\/(\d+)/.exec(url || ''); return m ? +m[1] : null; };
  async function updateItem(gl, it) {
    let pl, text, final;
    if (it.kind === 'run' && it.pid) { pl = await gl.pipeline(it.id, it.pid); text = `#${num(pl)} · ${pl.ref}`; final = DONE.has(pl.status); }
    else {
      const iid = mrIid(it.mrUrl);
      if (!iid) return Object.assign(it, { status: 'none', text: 'Unknown MR', final: true });
      const mr = await gl.mr(it.id, iid);
      if (mr.state === 'merged') {
        it.ref = mr.target_branch;
        const sha = mr.merge_commit_sha || mr.squash_commit_sha || mr.sha;
        pl = sha ? (await gl.pipelinesBySha(it.id, sha))[0] : null;
        if (!pl && mr.merged_at) { const t = new Date(mr.merged_at).getTime() - 60e3; pl = (await gl.pipelinesByRef(it.id, mr.target_branch)).filter(x => new Date(x.created_at || 0).getTime() >= t).sort((a, b) => a.id - b.id)[0]; }
        if (!pl) {
          Object.assign(it, { url: it.mrUrl, jobs: null, started: null, duration: null });
          if (Date.now() - new Date(mr.merged_at || it.since).getTime() > NO_PIPE_MS) Object.assign(it, { status: 'none', text: `Merged into ${mr.target_branch}, no pipeline after merge`, final: true });
          else Object.assign(it, { status: 'pending', text: `Merged into ${mr.target_branch}, waiting for pipeline…` });
          return;
        }
        pl = await gl.pipeline(it.id, pl.id); text = `#${num(pl)} · ${pl.ref} (merged)`; final = DONE.has(pl.status);
      } else if (mr.state === 'closed' || mr.state === 'locked') return Object.assign(it, { status: 'none', text: `MR ${mr.state}`, url: it.mrUrl, final: true });
      else {
        it.ref ??= mr.source_branch;
        const hp = mr.head_pipeline;
        if (!hp) return Object.assign(it, { status: 'none', text: 'MR has no pipeline', url: it.mrUrl, final: it.outcome !== 'AutoMerge' });
        pl = await gl.pipeline(it.id, hp.id);
        final = DONE.has(pl.status) && (it.outcome !== 'AutoMerge' || pl.status !== 'success');
        text = !final && pl.status === 'success' ? `#${num(pl)} · MR passed, waiting auto-merge` : `#${num(pl)} · MR`;
      }
    }
    let jobs = null; try { jobs = jobsJson(await gl.jobs(it.id, pl.id)); } catch { }
    const eff = effPipe(pl.status, jobs); if (eff !== pl.status) final = true;
    const started = pl.started_at || pl.created_at;
    Object.assign(it, { pid: pl.id, status: eff, url: pl.web_url, text, final, checked: Date.now(), started, duration: durOf(pl, started), done: DONE.has(eff) });
    it.failSince = final && pl.status === 'failed' ? (it.failSince || Date.now()) : null;
    it.ref ??= pl.ref;
    if (jobs) it.jobs = jobs;
  }
  let wakeFn = null;
  const wake = () => wakeFn?.();
  async function pipeLoop() {
    while (true) {
      let busy = false, watching = false;
      for (const w of cfg.workspaces) {
        if (!w.token || !w.sources.length) continue;
        const all = roundsOf(w.id).flatMap(r => r.items), t = Date.now();
        const failing = i => i.final && i.status === 'failed' && i.pid && i.failSince && t - i.failSince < 3600e3;
        const live = all.filter(i => (!i.final && i.status !== 'creating' && i.status !== 'finding') || (failing(i) && t - (i.checked || 0) >= 60e3));
        if (all.some(failing)) watching = true;
        if (!live.length) continue;
        if (live.some(i => !i.final)) busy = true;
        let gl; try { gl = client(w); } catch { continue; }
        await pool(live, 5, async it => {
          try { await updateItem(gl, it); }
          catch (e) { it.text = 'Read error: ' + desc(e); if (e.status === 404) Object.assign(it, { status: 'error', final: true }); }
          if (Date.now() - it.since > PIPE_MAX_MS) it.final = true;
        });
        flush(w.id);
      }
      // app ẩn (khoá máy / chuyển app): không hỏi GitLab, mở lại thì hỏi ngay
      await new Promise(ok => { wakeFn = ok; setTimeout(ok, document.hidden ? 60e3 : busy ? POLL_MS : watching ? 30e3 : 300e3); });
      wakeFn = null;
    }
  }
  document.addEventListener('visibilitychange', () => { if (!document.hidden) wake(); });

  // ------------------------------------------------------------------ nhận workspace từ mã QR của bản máy tính
  // Desktop (⚙ → QR điện thoại): "GLMR1:" + base64url(deflate-raw(JSON)). Không phải link: chỉ quét trong app, token không vào lịch sử trình duyệt.
  const QR_PREFIX = 'GLMR1:';
  async function decodeWs(text) {
    const i = (text || '').startsWith(QR_PREFIX) ? 0 : -1;
    if (i < 0) throw new GlErr('Không phải mã QR workspace của GitLab MR (desktop: ⚙ → QR điện thoại).');
    if (!('DecompressionStream' in window)) throw new GlErr('Trình duyệt cũ, không đọc được mã (cần iOS 16.4+ / Chrome 103+).');
    let b = text.slice(QR_PREFIX.length).trim().replace(/-/g, '+').replace(/_/g, '/');
    while (b.length % 4) b += '=';
    try {
      const bytes = Uint8Array.from(atob(b), c => c.charCodeAt(0));
      const txt = await new Response(new Blob([bytes]).stream().pipeThrough(new DecompressionStream('deflate-raw'))).text();
      const d = JSON.parse(txt);
      const list = d.v === 2 ? d.w : d.v === 1 ? [d] : null;   // v1: 1 workspace (bản desktop 1.9.43–1.9.45), v2: mọi workspace
      if (!Array.isArray(list) || !list.length || list.some(x => !x.t || !Array.isArray(x.s) || !x.s.length)) throw 0;
      return list;
    } catch { throw new GlErr('Mã QR hỏng hoặc thiếu – quét lại.'); }
  }
  async function importWs(text) {
    const list = await decodeWs(text);
    if (abort) throw new GlErr('Đang chạy dở, đợi xong (hoặc bấm Dừng) rồi quét lại.');
    const key = l => (l || []).map(x => x.trim().toLowerCase()).sort().join('|');
    const done = [];
    for (const d of list) {
      let w = cfg.workspaces.find(x => x.name === d.n || key(x.sources) === key(d.s)) || cfg.workspaces.find(x => !x.token && !x.sources.length);
      const isNew = !w;
      if (!w) { w = newWs(d.n || 'Workspace'); cfg.workspaces.push(w); }
      Object.assign(w, { name: d.n || w.name, sources: d.s, token: d.t, ignoreSsl: !!d.i, favorites: d.f || [], selected: d.sel || [],
        source: d.a || w.source, target: d.b || w.target, mode: d.m === 'branch' ? 'branch' : 'mr', branchBase: d.bb || '', branchName: d.bn || '' });
      delete states[w.id]; ls.del('cache.' + w.id);   // cấu hình mới -> tải lại danh sách repo
      done.push(w);
      log(`Đã nhận workspace '${w.name}' từ mã QR (${isNew ? 'thêm mới' : 'cập nhật'})`, 'success');
    }
    save();
    out({ type: 'toast', text: done.length === 1 ? `Đã nhận workspace '${done[0].name}'` : `Đã nhận ${done.length} workspace: ${done.map(w => w.name).join(', ')}` });
    await switchTo(done[0].id);   // workspace đang mở trên desktop đứng đầu
  }
  // Bản cũ của desktop (trước khi đổi sang GLMR1:) để token trong link "#ws=": không nhận, xoá khỏi thanh địa chỉ
  if (location.hash.startsWith('#ws=')) history.replaceState(null, '', location.pathname + location.search);

  let jsqr;
  const loadJsQR = () => jsqr || (jsqr = new Promise((ok, no) => {
    const sc = document.createElement('script'); sc.src = 'vendor/jsQR.js';
    sc.onload = () => window.jsQR ? ok(window.jsQR) : no(new Error('jsQR'));
    sc.onerror = () => { jsqr = null; no(new GlErr('Không tải được bộ đọc QR – kiểm tra mạng.')); };
    document.head.appendChild(sc);
  }));
  function readCanvas(src, w, h) {
    const k = Math.min(1, 800 / Math.max(w, h)), cw = Math.round(w * k), ch = Math.round(h * k);
    const c = readCanvas.c || (readCanvas.c = document.createElement('canvas'));
    c.width = cw; c.height = ch;
    const g = c.getContext('2d', { willReadFrequently: true });
    g.drawImage(src, 0, 0, cw, ch);
    return window.jsQR(g.getImageData(0, 0, cw, ch).data, cw, ch, { inversionAttempts: 'dontInvert' })?.data || '';
  }
  // Quét QR ngay trong app: trên iPhone app ở màn hình chính có bộ nhớ riêng, mở link trong Safari không vào được app
  async function scanQr() {
    const box = document.createElement('div');
    box.id = 'qrScan';
    box.innerHTML = `<video playsinline muted autoplay></video><div class="qf"></div>
      <div class="qt"><span>Hướng camera vào mã QR trên máy tính</span><br><small>Desktop: ⚙ → QR điện thoại</small></div>
      <div class="qa"><label class="btn">Chọn ảnh<input type="file" accept="image/*" hidden></label><button class="btn primary">Đóng</button></div>`;
    document.body.appendChild(box);
    const video = box.querySelector('video'), msg = t => { box.querySelector('.qt span').textContent = t; };
    let stream = null, done = false;
    const close = () => { done = true; stream?.getTracks().forEach(t => t.stop()); box.remove(); };
    const got = async text => {
      if (done || !text) return false;
      if (!text.startsWith(QR_PREFIX)) { msg('Mã này không phải QR workspace – mở ⚙ → QR điện thoại trên máy tính'); return false; }
      close();
      try { await importWs(text); } catch (e) { out({ type: 'error', text: desc(e) }); }
      return true;
    };
    box.querySelector('button').onclick = close;
    box.querySelector('input').onchange = async e => {
      const f = e.target.files?.[0]; if (!f) return;
      try {
        await loadJsQR();
        const bm = await createImageBitmap(f); const t = readCanvas(bm, bm.width, bm.height); bm.close?.();
        if (!t) msg('Không thấy mã QR trong ảnh'); else await got(t);
      } catch (err) { msg(desc(err)); }
    };
    try {
      await loadJsQR();
      if (!navigator.mediaDevices?.getUserMedia) throw new GlErr('Trình duyệt không cho mở camera – dùng nút Chọn ảnh (chụp màn hình mã QR).');
      stream = await navigator.mediaDevices.getUserMedia({ video: { facingMode: 'environment' }, audio: false });
      if (done) return stream.getTracks().forEach(t => t.stop());
      video.srcObject = stream; await video.play().catch(() => { });
      const tick = async () => {
        if (done) return;
        if (video.readyState >= 2 && video.videoWidth && await got(readCanvas(video, video.videoWidth, video.videoHeight))) return;
        setTimeout(tick, 150);
      };
      tick();
    } catch (e) {
      msg(e?.name === 'NotAllowedError' ? 'Chưa cho phép camera – bật lại trong Cài đặt, hoặc dùng nút Chọn ảnh.' : desc(e));
    }
  }

  // ------------------------------------------------------------------ nút riêng của bản điện thoại
  document.addEventListener('DOMContentLoaded', () => {
    const $ = q => document.querySelector(q);
    // Lớp nổi (danh sách workspace, popup tuỳ chọn MR, tấm job CI): chạm ra ngoài = chỉ đóng, nuốt luôn cú click đó
    // để không tick nhầm repo / bấm nhầm nút nằm bên dưới (desktop click ngoài thì đóng + click xuyên, điện thoại thì không nên).
    let swallow = 0;
    const layers = [];
    const dismissable = (isOpen, inside, close) => layers.push({ isOpen, inside, close });
    document.addEventListener('pointerdown', e => {
      for (const l of layers) if (l.isOpen() && !e.target.closest(l.inside)) { l.close(); swallow = Date.now() + 600; }
    }, true);
    document.addEventListener('click', e => {
      if (Date.now() < swallow) { e.preventDefault(); e.stopPropagation(); swallow = 0; }
    }, true);
    // Thanh dưới: thêm tab "Repo" (về danh sách repo). Desktop phải bấm lại tab đang mở mới đóng panel – trên điện thoại không ai biết.
    const PANES = { '#pipesp': '#btnPipes', '#logp': '#btnLog', '#mrp': '#btnMr' };
    const fg = $('.foot .fgrp');
    if (fg) {
      const home = document.createElement('button');
      home.id = 'btnHome'; home.title = 'Danh sách repo';
      home.innerHTML = '<svg viewBox="0 0 24 24"><path d="M4 11l8-7 8 7M6 9.5V20h12V9.5"/></svg>Repo';
      fg.prepend(home);
      const sync = () => {
        let any = false;
        for (const [p, b] of Object.entries(PANES)) { const open = !$(p).hidden; any ||= open; $(b)?.classList.toggle('on', open); }
        home.classList.toggle('on', !any);
        // Màn rộng: cột phải luôn có 1 panel (bấm lại tab đang mở / Esc làm trống cột → mở lại Pipeline)
        if (!any && wide.matches) setTimeout(() => { if (wide.matches && Object.keys(PANES).every(p => $(p).hidden)) $('#btnPipes')?.click(); }, 0);
      };
      const wide = matchMedia('(min-width:900px)');
      // Màn rộng: các tab (kèm số đếm) chuyển lên đầu cột panel bên phải; hẹp lại thì về thanh dưới.
      const foot = $('.foot'), dock = $('#dock');
      const place = () => { if (wide.matches) { if (fg.parentElement !== dock) dock.prepend(fg); } else if (fg.parentElement !== foot) foot.prepend(fg); sync(); };
      wide.addEventListener('change', place);
      // Màn rộng: bấm lại tab đang mở không đóng panel (desktop thì đóng) – cột phải luôn có nội dung
      fg.addEventListener('click', e => { const b = e.target.closest('button'); if (wide.matches && b?.classList.contains('on')) { e.stopPropagation(); e.preventDefault(); } }, true);
      // Repo = về danh sách: đóng cả panel dưới lẫn ⚙ (khi đã kết nối – chưa kết nối thì ⚙ là màn duy nhất có ích).
      home.onclick = () => {
        for (const p of Object.keys(PANES)) $(p).hidden = true;
        if (typeof S !== 'undefined' && S.connected) $('#conn').hidden = true;
        sync(); scrollTo(0, 0);
      };
      for (const p of Object.keys(PANES)) new MutationObserver(sync).observe($(p), { attributes: true, attributeFilter: ['hidden'] });
      place();
    }
    // Chọn workspace: thay hàng tab (nhiều workspace thì cuộn ngang / xuống nhiều hàng) bằng 1 nút "tên ▾" + danh sách dọc.
    // Danh sách chính là #wsTabs của ui.html (vẫn do renderWsTabs vẽ, click vẫn do ui.html xử lý) – chỉ đổi cách hiện.
    const tabs = $('#wsTabs'), top = $('.top');
    if (tabs && top) {
      const pick = document.createElement('button');
      pick.id = 'wsPick'; pick.type = 'button'; pick.setAttribute('aria-haspopup', 'listbox'); pick.setAttribute('aria-expanded', 'false');
      top.prepend(pick);
      // Logo + tên app: chỉ hiện ở màn rộng (mobile.css)
      const brand = document.createElement('div');
      brand.id = 'mBrand'; brand.setAttribute('translate', 'no');
      brand.innerHTML = '<img src="icon.png" alt="" width="28" height="28">GitLab MR';
      top.prepend(brand);
      const setOpen = on => {
        top.classList.toggle('ws-open', on); pick.setAttribute('aria-expanded', String(on));
        top.style.setProperty('--pick-x', pick.offsetLeft + 'px');   // danh sách thả xuống canh theo nút (màn rộng có logo bên trái)
      };
      const label = () => {
        const on = tabs.querySelector('.wstab.on'), n = tabs.querySelectorAll('.wstab').length;
        pick.innerHTML = `<span class="dot${on?.querySelector('.dot.ok') ? ' ok' : ''}"></span><b>${on ? on.querySelector('.t').textContent.replace(/[<>&]/g, '') : 'Workspace'}</b>` +
          (n > 1 ? `<em>${n}</em>` : '') + '<svg viewBox="0 0 24 24"><path d="M6 9l6 6 6-6"/></svg>';
        pick.disabled = !!tabs.querySelector('.wstab[disabled]');
      };
      new MutationObserver(label).observe(tabs, { childList: true, subtree: true, attributes: true, attributeFilter: ['class', 'disabled'] });
      label();
      pick.onclick = () => setOpen(!top.classList.contains('ws-open'));
      // Chạm workspace đang mở trong danh sách: chỉ đóng danh sách (desktop thì mở ⚙)
      tabs.addEventListener('click', e => { const b = e.target.closest('.wstab'); if (!b) return; if (b.classList.contains('on')) e.stopImmediatePropagation(); setOpen(false); }, true);
      dismissable(() => top.classList.contains('ws-open'), '#wsTabs,#wsPick', () => setOpen(false));
    }
    // Toast: chạm để tắt sớm; báo cho trình đọc màn hình. Link trống: nói rõ link sẽ hiện ở đây.
    const tt = $('#toast');
    if (tt) { tt.setAttribute('role', 'status'); tt.setAttribute('aria-live', 'polite'); tt.addEventListener('click', () => { tt.hidden = true; }); }
    // Danh sách trống lúc chưa kết nối: desktop bảo "bấm Kết nối", nhưng trên điện thoại nút đó nằm sau "Nhập tay" → chỉ đúng chỗ.
    const rowsEl = $('#rows');
    if (rowsEl) {
      const fixEmpty = () => {
        const e = rowsEl.querySelector('.empty');
        if (e && /^Nhập URL group/.test(e.textContent.trim())) e.innerHTML = 'Chưa kết nối GitLab.<br>Bấm <b>⚙</b> → <b>Quét QR từ máy tính</b>';
      };
      new MutationObserver(fixEmpty).observe(rowsEl, { childList: true });
      fixEmpty();
    }
    // Panel Pipeline: câu chữ của desktop ("Tick repos above", màn trống tiếng Anh) không khớp bố cục mobile / web → viết lại
    const pf = $('#pipeFor'), pb = $('#pipeBody');
    if (pf) new MutationObserver(() => {
      const t = pf.textContent, m = /^For (\d+) ticked/.exec(t);
      const v = m ? `Áp dụng cho ${m[1]} repo đang tick:` : /^Tick repos/.test(t) ? 'Tick repo trong danh sách để chạy pipeline:' : null;
      if (v && v !== t) pf.textContent = v;
    }).observe(pf, { childList: true, characterData: true, subtree: true });
    if (pb) {
      const fixP = () => { const e = pb.querySelector(':scope > .pempty'); if (e && /^No rounds/.test(e.textContent)) e.innerHTML = '<b>Chưa có pipeline nào</b><br>Tick repo, nhập branch rồi bấm <b>Old pipeline</b> (lấy pipeline có sẵn) hoặc <b>New pipeline</b>. Merge xong pipeline cũng tự hiện ở đây.'; };
      new MutationObserver(fixP).observe(pb, { childList: true }); fixP();
    }
    $('#mrText')?.setAttribute('placeholder', 'Chưa có link. Tạo MR / tạo branch xong, link kết quả hiện ở đây để copy.');
    // Thanh dưới kiểu app: icon trên, chữ dưới, badge số nằm ở góc icon. Badge gốc của ui.html ("2 running", "2 fail", số log,
    // số link) bị ẩn; mỗi cái có 1 bản sao chỉ chứa số, cập nhật theo bản gốc. Pipeline chỉ hiện 1 badge: fail (đỏ) nếu có, không thì running.
    const marks = [];
    for (const el of document.querySelectorAll('.fgrp .cnt, .fgrp .badge')) {
      const m = document.createElement('i');
      m.className = 'mb'; m.setAttribute('aria-hidden', 'true');
      el.parentElement.appendChild(m);
      marks.push({ el, m });
      const sync = () => {
        const v = (el.textContent.match(/\d+/) || [''])[0];
        m.textContent = +v > 99 ? '99+' : v;
        m.hidden = el.hidden || !v || v === '0';
        m.classList.toggle('bad', el.classList.contains('bad') || el.classList.contains('badge'));
        const f = marks.find(x => x.el.id === 'pipeFail'), r = marks.find(x => x.el.id === 'pipeBadge');
        if (f && r && !f.m.hidden) r.m.hidden = true;
      };
      new MutationObserver(sync).observe(el, { childList: true, characterData: true, subtree: true, attributes: true, attributeFilter: ['hidden', 'class'] });
      sync();
    }
    // Popup job của pipeline. Desktop: rê chuột vào = popup, click = mở pipeline trên GitLab, rê ra = tắt.
    // Điện thoại không có rê chuột: chạm ô CI vừa bật popup vừa nhảy sang GitLab, rồi popup kẹt lại. Trên điện thoại:
    // chạm ô CI = bật / tắt popup (không mở GitLab – đã có "Mở pipeline ↗" trong popup và nút ↗), chạm ra ngoài = tắt.
    const pop = $('#ciPop');
    if (pop) {
      const close = () => { pop.hidden = true; if (typeof hidePipePop === 'function') hidePipePop(true); };
      document.addEventListener('mouseover', e => { if (e.target.closest?.('[data-pipe]')) e.stopPropagation(); }, true);
      document.addEventListener('mouseout', e => { if (e.target.closest?.('[data-pipe]')) e.stopPropagation(); }, true);
      pop.addEventListener('mouseleave', e => e.stopImmediatePropagation(), true);
      document.addEventListener('click', e => {
        const c = e.target.closest('[data-pipe]');
        if (!c || c.closest('#ciPop') || typeof showPipePop !== 'function') return;
        e.preventDefault(); e.stopPropagation();
        const id = c.closest('#rows') ? +c.dataset.pipe : c.dataset.pipe;
        if (!pop.hidden && String(pipePopId) === String(id)) close(); else showPipePop(c, id);
      }, true);
      dismissable(() => !pop.hidden, '#ciPop,[data-pipe]', close);
    }
    const opts = $('#pop');
    if (opts) dismissable(() => !opts.hidden, '#pop,#btnOpts', () => { opts.hidden = true; $('#btnOpts')?.classList.remove('on'); });
    // Dòng version cuối ⚙ (desktop hiện ở góc trái, mobile ẩn chỗ đó) + nút lấy bản mới ngay
    const conn = $('#conn');
    if (conn) {
      const v = document.createElement('div');
      v.id = 'mVer';
      v.innerHTML = `<span>GitLab MR v${window.GLMR_VERSION || '?'} · <span class="mver-phone">điện thoại</span><span class="mver-web">bản web</span></span><button class="btn sm">Tải bản mới</button>`;
      v.querySelector('button').onclick = () => {
        const go = () => location.reload();
        navigator.serviceWorker?.getRegistration().then(r => r?.update()).then(go, go) ?? go();
      };
      conn.appendChild(v);
    }
    // Cài đặt workspace: nút quét QR từ bản máy tính (khỏi nhập link + token)
    const cb = $('#btnConnect');
    if (cb) {
      const b = document.createElement('button');
      b.id = 'btnScan'; b.className = 'btn';
      b.innerHTML = '<svg viewBox="0 0 24 24"><path d="M4 8V4h4M16 4h4v4M20 16v4h-4M8 20H4v-4M8 8h3v3H8zM13 13h3v3h-3z"/></svg>Quét QR từ máy tính';
      b.onclick = () => scanQr().catch(e => out({ type: 'error', text: desc(e) }));
      cb.before(b);
      // Quét QR là có đủ link + token -> ẩn hết phần nhập tay (link, token, SSL, Kết nối), chỉ hiện khi bấm "Nhập tay"
      const manual = [...document.querySelectorAll('.conn .src-head, #url, .conn .cred, .conn > label.mini, #btnConnect')];
      const t = document.createElement('button');
      t.id = 'btnTokTay';
      const show = on => { manual.forEach(e => { e.hidden = !on; }); t.textContent = on ? 'Ẩn nhập tay' : 'Nhập tay (link + token)'; };
      t.onclick = () => { const on = $('#url').hidden; show(on); if (on) $('#url')?.focus(); };
      b.after(t);
      show(false);
    }
  });

  // ------------------------------------------------------------------ bàn phím điện thoại
  // Ô branch / URL / token: tắt tự viết hoa + tự sửa (iOS biến "pre-uat" thành "Pre-uat"), đặt nút Enter cho đúng việc.
  document.addEventListener('DOMContentLoaded', () => {
    const set = (sel, attrs) => document.querySelectorAll(sel).forEach(e => { for (const [k, v] of Object.entries(attrs)) e.setAttribute(k, v); });
    const plain = { autocapitalize: 'none', autocorrect: 'off', spellcheck: 'false', autocomplete: 'off' };
    set('input:not([type=checkbox]):not([type=file]):not([type=date]):not([type=time]),textarea', plain);
    set('#source,#target,#pipeRef', { enterkeyhint: 'done' });
    set('#filter', { enterkeyhint: 'search', type: 'search' });
    set('#url', { inputmode: 'url' });
    set('#token', { enterkeyhint: 'go', autocomplete: 'off' });
  });
  // iPhone: bàn phím bật lên đẩy cả trang lên, tắt đi không tự kéo về -> trang "dính" lệch, mất thanh trên. Trang không bao giờ cần cuộn
  // (danh sách / panel tự cuộn bên trong), nên hễ lệch mà không đang gõ thì đưa về đầu.
  const typing = () => /^(INPUT|TEXTAREA|SELECT)$/.test(document.activeElement?.tagName || '');
  const unshift = () => { if ((scrollY || document.documentElement.scrollTop || document.body.scrollTop) && !typing()) { scrollTo(0, 0); document.body.scrollTop = 0; } };
  document.addEventListener('focusout', () => setTimeout(unshift, 80));
  addEventListener('scroll', () => requestAnimationFrame(unshift), { passive: true });
  window.visualViewport?.addEventListener('resize', () => setTimeout(unshift, 80));
  // Không tự bật bàn phím khi app tự focus (mở app, đổi workspace): chỉ focus ô nhập khi người dùng vừa chạm.
  const focus0 = HTMLElement.prototype.focus;
  HTMLElement.prototype.focus = function (...a) {
    if ((this.tagName === 'INPUT' || this.tagName === 'TEXTAREA') && navigator.userActivation && !navigator.userActivation.isActive) return;
    return focus0.apply(this, a);
  };

  // ------------------------------------------------------------------ nhận tin từ ui.html
  const DESKTOP_ONLY = 'Chỉ có trên bản máy tính';
  async function handle(m) {
    switch (m.type) {
      case 'ready':
        out({ type: 'init', pipeNotify: '', pipeWindow: '', title: cfg.title, merge: cfg.merge, autoMerge: cfg.autoMerge, removeSource: cfg.removeSource, squash: cfg.squash, branches: cfg.branches });
        out({ type: 'appVersion', version: (window.GLMR_VERSION || '') + ' mobile' });
        out({ type: 'lock', locked: false, active: false, mode: 'device' });
        out({ type: 'proxyProfiles', items: [] });
        out({ type: 'sched', items: [] });
        await switchTo(ws.id);
        if (!pipeLoop.started) { pipeLoop.started = true; pipeLoop(); }
        return;
      case 'switch': if (!abort) await switchTo(m.id); return;
      case 'addWs': {
        if (abort) return;
        let n = 1; while (cfg.workspaces.some(w => w.name === `Workspace ${n}`)) n++;
        const w = newWs(`Workspace ${n}`, ws); cfg.workspaces.push(w); save();
        return switchTo(w.id);
      }
      case 'deleteWs': {
        if (abort) return;
        const w = cfg.workspaces.find(x => x.id === m.id); if (!w) return;
        cfg.workspaces = cfg.workspaces.filter(x => x !== w);
        delete states[w.id]; delete rounds[w.id]; ls.del('cache.' + w.id); ls.del('pipes.' + w.id);
        if (!cfg.workspaces.length) cfg.workspaces.push(newWs('Workspace 1'));
        save(); log(`Đã xoá workspace '${w.name}'`, 'warn');
        return switchTo(ws.id === w.id ? cfg.workspaces[0].id : ws.id);
      }
      case 'connect': return guard(s => connect(m, s));
      case 'run':
        if (ws.readOnly && !m.dryRun) throw new GlErr('Token của workspace này chỉ có quyền đọc, không thực hiện được thao tác ghi.');
        return guard(s => runBatch(m, s));
      case 'loadBranches': return guard(s => loadBranches(m.ids || [], s));
      case 'stop': abort?.abort(); log('Đang dừng… (project đang chạy dở sẽ xong bước hiện tại)', 'warn'); return;
      case 'open': if (m.url) window.open(m.url, '_blank', 'noopener'); return;
      case 'copy':
        try { await navigator.clipboard.writeText(m.text || ''); }
        catch { const t = document.createElement('textarea'); t.value = m.text || ''; document.body.appendChild(t); t.select(); document.execCommand('copy'); t.remove(); }
        return;
      case 'options': applyOptions(m); return;
      case 'selection': ws.selected = m.paths || []; save(); return;
      case 'favorite':
        ws.favorites = ws.favorites.filter(x => x.toLowerCase() !== (m.path || '').toLowerCase());
        if (m.on && m.path) ws.favorites.push(m.path);
        save(); return;
      case 'checkUpdate': out({ type: 'toast', text: 'Bản điện thoại tự cập nhật khi mở lại (kéo xuống / đóng app rồi mở)' }); return;
      case 'pipeNotify': return;
      // ---- panel Pipeline
      case 'pipeRun': {
        if (ws.readOnly) throw new GlErr('Token chỉ đọc.');
        const { ref, targets } = pick(m); if (!ref) throw new GlErr('Nhập branch cần chạy pipeline.');
        remember(ref); save(); out({ type: 'branches', branches: cfg.branches });
        const round = { id: uid(), title: `New pipeline · ${ref}`, at: now().toISOString(), items: targets.map(p => item(p, { ref, status: 'creating', text: 'Creating…' })) };
        addRound(ws, round);
        log(`── [${ws.name}] Chạy pipeline trên ${ref} · ${targets.length} project`);
        createPipelines(ws, round.items);
        return;
      }
      case 'pipeImport': {
        const { ref, targets } = pick(m); if (!ref) throw new GlErr('Nhập branch của pipeline cần tìm.');
        const days = Math.min(365, Math.max(1, +m.days || 3));
        remember(ref); save();
        const round = { id: uid(), title: `Old pipeline · ${ref} (${days}d)`, at: now().toISOString(), items: targets.map(p => item(p, { ref, status: 'finding', text: 'Finding…' })) };
        addRound(ws, round);
        importPipelines(ws, round.items, ref, days);
        return;
      }
      case 'pipeRefresh': {
        const list = roundsOf(ws.id);
        let items = m.scope === 'all' ? list.flatMap(r => r.items) : (list.find(r => r.id === m.round)?.items || []).filter(i => m.scope === 'round' || i.id === +m.id);
        items = items.filter(i => i.status !== 'creating' && i.status !== 'finding' && !(i.kind === 'run' && !i.pid));
        for (const it of items) Object.assign(it, { final: false, since: Date.now(), checked: null });
        out({ type: 'toast', text: items.length ? `Refreshing ${items.length}…` : 'Nothing to refresh' });
        wake(); return;
      }
      case 'pipeRetry': {
        const it = findItem(m);
        if (!it.ref) throw new GlErr('Chưa biết branch của pipeline này – đợi tìm xong pipeline rồi chạy lại.');
        Object.assign(it, { kind: 'run', pid: null, status: 'creating', text: 'Creating…', final: false, done: false, url: null, jobs: null, started: null, duration: null });
        sendPipes(ws.id); createPipelines(ws, [it]); return;
      }
      case 'pipeCancel': {
        const it = findItem(m); if (!it.pid) throw new GlErr('Chưa có pipeline để huỷ.');
        const pl = await client(ws).cancelPipeline(it.id, it.pid); it.status = pl.status; sendPipes(ws.id); wake(); return;
      }
      case 'jobRetry': {
        const it = findItem(m), j = (it.jobs || []).find(x => x.id === +m.job);
        if (!j) throw new GlErr('Không thấy job – bấm Refresh rồi thử lại.');
        if (j.br) throw new GlErr('Đây là job trigger pipeline con – retry trên GitLab.');
        if (['running', 'pending', 'created', 'preparing', 'waiting_for_resource', 'scheduled'].includes(j.st)) throw new GlErr(`${j.n} đang chạy / chờ.`);
        const gl = client(ws);
        if (j.st === 'manual') await gl.playJob(it.id, j.id); else await gl.retryJob(it.id, j.id);
        log(`[${it.path}] Retry job ${j.n}`, 'success'); resume(it, `Retry ${j.n}`); flush(ws.id); wake(); return;
      }
      case 'pipeRetryFailed': {
        const r = roundsOf(ws.id).find(x => x.id === m.round); if (!r) throw new GlErr('Không còn lượt này – mở lại panel.');
        const hasFailed = i => i.pid && (i.status === 'failed' || (i.jobs || []).some(j => j.st === 'failed' && !j.af));
        const items = r.items.filter(i => (m.id == null || i.id === +m.id) && hasFailed(i));
        if (!items.length) throw new GlErr('Không có pipeline nào fail để retry.');
        const gl = client(ws);
        await pool(items, 5, async it => {
          try { await gl.retryPipeline(it.id, it.pid); log(`[${it.path}] Retry failed pipeline #${it.pid}`, 'success'); resume(it, `#${it.pid} · retrying failed jobs`); }
          catch (e) { it.text = 'Retry failed: ' + desc(e); log(`[${it.path}] Retry failed lỗi: ${desc(e)}`, 'error'); }
        });
        flush(ws.id); wake(); return;
      }
      case 'pipeRerun': {
        const stage = (m.stage || '').trim(); if (!stage) throw new GlErr('Chọn step cần chạy lại.');
        const r = roundsOf(ws.id).find(x => x.id === m.round); if (!r) throw new GlErr('Không còn lượt này – mở lại panel.');
        const ids = m.ids ? new Set(m.ids) : null;
        const items = r.items.filter(i => i.jobs?.some(j => j.s === stage) && (!ids || ids.has(i.id)) && (!m.only || i.jobs.some(j => j.s === stage && (j.st === 'failed' || j.st === 'canceled'))));
        if (!items.length) throw new GlErr('Không có repo nào có step này' + (m.only ? ' ở trạng thái fail / huỷ.' : '.'));
        log(`── [${ws.name}] Chạy lại step "${stage}" · ${items.length} repo`);
        const gl = client(ws);
        await pool(items, 5, async it => {
          let done = 0; const skip = [];
          try {
            for (const j of it.jobs.filter(x => x.s === stage)) {
              if (!j.id || j.br) { skip.push(`${j.n} (trigger job – retry on GitLab)`); continue; }
              if (['running', 'pending', 'created', 'preparing', 'waiting_for_resource', 'scheduled'].includes(j.st)) { skip.push(`${j.n} (running)`); continue; }
              if (j.st === 'manual') await gl.playJob(it.id, j.id); else await gl.retryJob(it.id, j.id);
              done++;
            }
            Object.assign(it, { final: false, done: false, since: Date.now(),
              text: done ? `Re-ran ${stage} (${done} jobs)` + (skip.length ? `, skipped: ${skip.join('; ')}` : '') : `${stage}: nothing re-ran – ${skip.join('; ')}` });
          } catch (e) { it.text = `Re-run ${stage} failed: ${desc(e)}`; log(`[${it.path}] Chạy lại step ${stage} lỗi: ${desc(e)}`, 'error'); }
        });
        flush(ws.id); wake(); return;
      }
      case 'pipeClear': { const id = ws.id; rounds[id] = roundsOf(id).filter(r => !r.items.every(i => i.final)); flush(id); return; }
      case 'unlock': case 'lockNow': case 'authReply': return;
      default: out({ type: 'toast', text: DESKTOP_ONLY, err: true });
    }
  }
})();
