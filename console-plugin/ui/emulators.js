// 模拟器页（只读）：设备清单、谁占着、暂停和失联、排队的后台任务。数据来自模拟器管家自己的本机接口。
// 从中控台自带版搬来，样子和操作与它一致。
'use strict';

window.createEmulatorsView = function ({ esc, formatClock, formatFullTime, formatDuration, fetchData, isActive, setTopbar, openTask, canOpenTask, renderSidebar }) {
  const $ = function (id) { return document.getElementById(id); };
  const view = $('view-emulators');
  const FILTERS = [
    ['all', '全部'],
    ['running', '已开机'],
    ['active', '占用或异常'],
    ['ld', '雷电'],
    ['mumu', 'MuMu']
  ];
  const state = { data: null, error: '', loading: false, filter: 'all' };

  function pill(kind, text, pulse) {
    return '<span class="status-pill ' + kind + '"><span class="dot' + (pulse ? ' pulse' : '') + '"></span>' + esc(text) + '</span>';
  }

  function formatAutoClose(seconds) {
    if (!Number.isFinite(seconds) || seconds < 0) return '';
    if (seconds < 60) return seconds + ' 秒';
    const min = Math.ceil(seconds / 60);
    return '约 ' + min + ' 分钟';
  }

  function isAttention(d) {
    const o = d.ownership || {};
    return !o.ok || o.draining || o.paused || o.globalPaused || o.state === 'held' || o.state === 'busy' ||
      (d.queuedTasks && d.queuedTasks.length > 0) || (d.runningTasks && d.runningTasks.length > 0);
  }

  function matchesFilter(d, filter) {
    if (filter === 'running') return Boolean(d.running);
    if (filter === 'active') return isAttention(d);
    if (filter === 'ld' || filter === 'mumu') return d.kind === filter;
    return true;
  }

  function ownershipPill(d) {
    const o = d.ownership || {};
    if (!o.ok) return pill('danger', '占用未知', false);
    if (o.draining) return pill('danger', '已失联', true);
    if (o.paused) return pill('attention', o.retryAfter > 0 ? '你在操作 · 剩 ' + o.retryAfter + ' 秒' : '你在操作', false);
    if (o.globalPaused) return pill('attention', '全部暂停', false);
    if (o.state === 'held') return pill('review', '占用中', true);
    if (o.state === 'busy') return pill('attention', '忙碌', false);
    return pill('idle', '空闲', false);
  }

  function cardTone(d) {
    const o = d.ownership || {};
    if (!o.ok || o.draining) return ' is-danger';
    if (o.paused || o.globalPaused || o.state === 'busy') return ' is-warn';
    if (o.state === 'held') return ' is-held';
    return '';
  }

  function renderTaskChip(t, now, showWait) {
    const meta = [t.client, t.model].filter(Boolean).join(' / ');
    const wait = showWait && t.since ? '已等 ' + (formatDuration(Math.max(0, now - t.since)) || '0秒') :
      !showWait && t.since ? '已跑 ' + (formatDuration(Math.max(0, now - t.since)) || '0秒') : '';
    const extra = [meta, wait, showWait && t.waitingFor ? '等「' + t.waitingFor + '」' : ''].filter(Boolean).join(' · ');
    const body = '<strong>' + esc(t.name) + '</strong>' + (extra ? '<span class="emu-task-meta">' + esc(extra) + '</span>' : '');
    if (openTask && t.id && (!canOpenTask || canOpenTask())) {
      return '<button type="button" class="emu-task-chip" data-emu-task="' + esc(t.id) + '" title="在工作台查看这个后台任务">' + body + '</button>';
    }
    return '<span class="emu-task-chip static">' + body + '</span>';
  }

  function renderConnection(d) {
    const parts = [];
    if (d.running) {
      parts.push(d.adbState === 'device' ? '已连上' : '没连上（' + (d.adbState || 'offline') + '）');
    } else {
      parts.push('未启动');
    }
    if (d.serial) parts.push(d.serial);
    if (d.running && d.pid > 0) parts.push('PID ' + d.pid);
    return parts.join(' · ');
  }

  function renderHolderRows(d, now) {
    const o = d.ownership || {};
    const runningTasks = d.runningTasks || [];
    const rows = [];

    if (o.state === 'held') {
      let whoHtml = '';
      if (o.window) {
        whoHtml = '<span class="emu-strong">窗口「' + esc(o.window) + '」</span>';
      } else if (runningTasks.length) {
        whoHtml = '<span class="emu-strong">后台任务</span><span class="emu-chip-list">' +
          runningTasks.map(function (t) { return renderTaskChip(t, now, false); }).join('') + '</span>';
      } else {
        whoHtml = '<span class="emu-strong">' + esc(o.holderName || '别的程序') + '</span>';
      }
      rows.push('<div class="emu-row"><span class="emu-label">被谁占着</span><div class="emu-val">' + whoHtml + '</div></div>');

      const whatParts = [];
      if (o.taskLabel || o.owner) whatParts.push(esc(o.taskLabel || o.owner));
      if (o.lastAction) {
        const actionTime = o.lastActionAt ? '（' + esc(formatClock(o.lastActionAt)) + '）' : '';
        whatParts.push('<span class="emu-muted">最近操作：' + esc(o.lastAction) + actionTime + '</span>');
      }
      rows.push('<div class="emu-row"><span class="emu-label">正在做什么</span><div class="emu-val">' +
        (whatParts.length ? whatParts.join(' · ') : '<span class="emu-muted">没说</span>') + '</div></div>');

      let durationHtml = '';
      if (o.acquiredAt) {
        const dur = formatDuration(Math.max(0, now - o.acquiredAt)) || '0秒';
        durationHtml = '<span title="' + esc(formatFullTime ? formatFullTime(o.acquiredAt) : formatClock(o.acquiredAt)) + '">已占 ' +
          esc(dur) + '（始于 ' + esc(formatClock(o.acquiredAt)) + '）</span>';
      } else {
        durationHtml = '';
      }
      if (durationHtml) rows.push('<div class="emu-row"><span class="emu-label">占了多久</span><div class="emu-val">' + durationHtml + '</div></div>');
    } else if (o.state === 'busy') {
      rows.push('<div class="emu-row"><span class="emu-label">占用状态</span><div class="emu-val">' +
        esc(o.reason || '设备忙碌') + '</div></div>');
      if (runningTasks.length) {
        rows.push('<div class="emu-row"><span class="emu-label">在用它的后台任务</span><div class="emu-val"><span class="emu-chip-list">' +
          runningTasks.map(function (t) { return renderTaskChip(t, now, false); }).join('') + '</span></div></div>');
      }
    } else if (runningTasks.length) {
      rows.push('<div class="emu-row"><span class="emu-label">在用它的后台任务</span><div class="emu-val"><span class="emu-chip-list">' +
        runningTasks.map(function (t) { return renderTaskChip(t, now, false); }).join('') + '</span></div></div>');
    }

    return rows.join('');
  }

  function renderNotes(d) {
    const o = d.ownership || {};
    const notes = [];
    if (o.draining) {
      notes.push('<div class="emu-note danger"><strong>失联：</strong>' + esc(o.reason || '占着它的任务失联了，等手上那步做完就放开') + '</div>');
    }
    if (o.paused) {
      const msg = o.reason && !o.draining ? o.reason : ('你在手动操作，AI 先停着' + (o.retryAfter > 0 ? '，' + o.retryAfter + ' 秒后重新检查' : ''));
      notes.push('<div class="emu-note warn"><strong>暂停：</strong>' + esc(msg) + '</div>');
    } else if (o.globalPaused) {
      notes.push('<div class="emu-note warn"><strong>暂停：</strong>' + esc(o.reason || '模拟器操作全部暂停了') + '</div>');
    }
    if (!o.ok) {
      notes.push('<div class="emu-note danger"><strong>状态未知：</strong>' + esc(o.reason || '读不到谁在用（EmuWarden 没在运行）') + '</div>');
    } else if (o.state === 'held' && o.reason && !o.draining && !o.paused && !o.globalPaused) {
      notes.push('<div class="emu-note warn">' + esc(o.reason) + '</div>');
    }
    if (o.note) {
      notes.push('<div class="emu-note info">' + esc(o.note) + '</div>');
    }
    return notes.join('');
  }

  function renderQueue(d, now) {
    const queued = d.queuedTasks || [];
    if (!queued.length) return '';
    return '<div class="emu-row"><span class="emu-label">排队中（' + queued.length + '）</span><div class="emu-val"><span class="emu-chip-list">' +
      queued.map(function (t) { return renderTaskChip(t, now, true); }).join('') + '</span></div></div>';
  }

  function renderCard(d, now) {
    const o = d.ownership || {};
    const extraPills = [];
    if (o.readers > 0) extraPills.push(pill('transition', '后台读取 ' + o.readers + ' 个', false));
    if (o.autoCloseIn != null) extraPills.push('<span class="emu-tag">' + esc(formatAutoClose(o.autoCloseIn)) + '后自动关</span>');

    return '<article class="emu-card' + cardTone(d) + '" data-emu-device="' + esc(d.device) + '">' +
      '<div class="emu-head">' +
        '<div class="emu-title-wrap">' +
          '<span class="emu-kind ' + esc(d.kind || 'other') + '">' + esc(d.kindLabel || d.kind || '模拟器') + '</span>' +
          '<h3 class="emu-name">' + esc(d.name) + '</h3>' +
          '<code class="emu-id">' + esc(d.device) + '</code>' +
        '</div>' +
        '<div class="emu-pills">' +
          pill(d.running ? 'running' : 'idle', d.running ? '已开机' : '未开机', false) +
          ownershipPill(d) +
          extraPills.join('') +
        '</div>' +
      '</div>' +
      '<div class="emu-body">' +
        '<div class="emu-rows">' +
          '<div class="emu-row"><span class="emu-label">连接</span><div class="emu-val emu-mono">' + esc(renderConnection(d)) + '</div></div>' +
          renderHolderRows(d, now) +
          renderQueue(d, now) +
        '</div>' +
        renderNotes(d) +
      '</div>' +
    '</article>';
  }

  function renderEvents(d) {
    const events = Array.isArray(d.events) ? d.events : [];
    if (!events.length) return '';
    return '<article class="emu-card emu-events"><div class="emu-head"><div class="emu-title-wrap">' +
        '<h3 class="emu-name">最近的拦截和绕过</h3></div></div><div class="emu-body"><div class="emu-rows">' +
      events.map(function (e) {
        const where = e.device && e.device !== '-' && e.device !== '?' ? '<code class="emu-id">' + esc(e.device) + '</code> ' : '';
        return '<div class="emu-row"><span class="emu-label" title="' + esc(e.at ? (formatFullTime ? formatFullTime(e.at) : formatClock(e.at)) : '') + '">' +
          esc(e.at ? formatClock(e.at) : '') + '</span><div class="emu-val"><span class="emu-tag">' + esc(e.kindLabel || e.kind) + '</span> ' + where +
          '<span class="emu-strong">' + esc(e.who) + '</span> ' + esc(e.text) +
          (e.repeat > 0 ? '<span class="emu-muted">（又有 ' + e.repeat + ' 次）</span>' : '') + '</div></div>';
      }).join('') + '</div></div></article>';
  }

  function html(d, nowOverride) {
    const now = Number.isFinite(nowOverride) ? nowOverride : (Number(d.at) || Date.now());
    const devices = Array.isArray(d.devices) ? d.devices : [];
    const banners = [];
    if (d.error) {
      banners.push('<div class="alert-box visible" role="alert"><span>' + esc(d.error) + '</span></div>');
    } else if (!d.serviceOk) {
      banners.push('<div class="alert-box visible warn" role="status"><span>读不到谁在用（EmuWarden 没在运行）' +
        (d.serviceError ? '：' + esc(d.serviceError) : '') + '。现在只看得到开没开机，看不到谁在用。</span></div>');
    }
    if (devices.some(function (x) { return x.ownership && x.ownership.globalPaused; })) {
      banners.push('<div class="alert-box visible warn" role="status"><span>模拟器操作全部暂停了，AI 现在点不了模拟器。</span></div>');
    }
    if (d.schedulerOk === false && d.schedulerError) {
      banners.push('<div class="alert-box visible warn" role="status"><span>后台派活程序没连上（' + esc(d.schedulerError) + '），看不到排队的后台任务。</span></div>');
    }

    const filters = '<div class="emu-controls"><div class="role-pills" role="group" aria-label="筛选模拟器">' +
      FILTERS.map(function (f) {
        const count = devices.filter(function (x) { return matchesFilter(x, f[0]); }).length;
        const on = state.filter === f[0];
        return '<button type="button" class="role-pill' + (on ? ' active' : '') + '" data-emu-filter="' + f[0] + '" aria-pressed="' + on + '">' +
          '<span>' + f[1] + '</span><span class="pill-num">' + count + '</span></button>';
      }).join('') +
    '</div></div>';

    const shown = devices.filter(function (x) { return matchesFilter(x, state.filter); });
    let listHtml = '';
    if (!devices.length) {
      listHtml = d.error ? '' : '<div class="empty-state"><h3>本机没有检测到雷电或 MuMu 实例</h3><p>安装并配置雷电或 MuMu 后会自动出现在这里。</p></div>';
    } else if (!shown.length) {
      listHtml = '<div class="empty-state"><h3>当前筛选下没有模拟器</h3><p>切换回「全部」查看本机全部实例。</p></div>';
    } else {
      listHtml = '<div class="emu-list">' + shown.map(function (item) { return renderCard(item, now); }).join('') + '</div>';
    }

    const foot = renderEvents(d);
    return banners.join('') + (devices.length ? filters : '') + listHtml + foot;
  }

  function hasAlert() {
    const d = state.data;
    if (!d) return false;
    if (d.error || !d.serviceOk) return true;
    return (d.devices || []).some(function (x) {
      const o = x.ownership || {};
      return o.draining || o.paused || o.globalPaused;
    });
  }

  function badgeCount() {
    if (!state.data || !state.data.summary) return 0;
    return Number(state.data.summary.running) || 0;
  }

  function renderTopbar() {
    const d = state.data;
    let tone = '';
    let text = '正在读取…';
    if (state.error || (d && d.error)) {
      tone = 'stale';
      text = '读取失败';
    } else if (!d) {
      tone = 'loading';
      text = '正在读取…';
    } else if (!d.serviceOk) {
      tone = 'stale';
      text = 'EmuWarden 未连接 · 更新于 ' + formatClock(d.at);
    } else {
      const s = d.summary || {};
      const parts = ['共 ' + (s.total || 0) + ' 台', (s.running || 0) + ' 台开机'];
      if (s.held) parts.push(s.held + ' 台占用中');
      if (s.draining) parts.push(s.draining + ' 台失联');
      if (s.paused) parts.push(s.paused + ' 台暂停');
      if (s.queued) parts.push(s.queued + ' 个排队');
      tone = (s.draining || s.paused) ? 'stale' : 'live';
      text = '更新于 ' + formatClock(d.at) + ' · ' + parts.join('，');
    }
    const actions =
      '<button type="button" class="btn btn-secondary' + (state.loading ? ' spinning' : '') + '" id="topRefreshEmulatorsBtn" title="立即重新读取模拟器状态 (F5)">' +
        '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"><path d="M21 12a9 9 0 1 1-2.64-6.36"/><polyline points="21 3 21 9 15 9"/></svg>' +
        '<span>刷新</span>' +
      '</button>';
    setTopbar({ pill: { text: text, tone: tone }, actions: actions });
  }

  function render() {
    if (!view) return;
    const next = state.error
      ? '<div class="alert-box visible" role="alert"><span>' + esc(state.error) + '</span></div>'
      : state.data
        ? html(state.data)
        : '<div class="empty-state"><h3>正在读取模拟器状态…</h3></div>';
    if (view.__html !== next) {
      view.innerHTML = next;
      view.__html = next;
    }
    if (renderSidebar) renderSidebar();
    if (isActive()) renderTopbar();
  }

  let seq = 0;
  async function load(manual) {
    if (state.loading && !manual) return;
    const req = ++seq;
    state.loading = true;
    if (manual && isActive()) renderTopbar();
    try {
      const data = await fetchData();
      if (req !== seq) return;
      state.data = data;
      state.error = '';
    } catch (_) {
      if (req !== seq) return;
      state.error = '读取模拟器状态失败，点右上角刷新再试。';
    } finally {
      if (req === seq) {
        state.loading = false;
        render();
      }
    }
  }

  if (view && view.addEventListener) {
    view.addEventListener('click', function (e) {
      const filterBtn = e.target.closest('[data-emu-filter]');
      if (filterBtn) {
        state.filter = filterBtn.getAttribute('data-emu-filter') || 'all';
        render();
        return;
      }
      const taskBtn = e.target.closest('[data-emu-task]');
      if (taskBtn && openTask) {
        openTask(taskBtn.getAttribute('data-emu-task'));
      }
    });
  }

  return { state: state, load: load, render: render, renderTopbar: renderTopbar, html: html, hasAlert: hasAlert, badgeCount: badgeCount };
};

if (window.Console) window.Console.register('emulators', function (host) {
  // 管家停掉时外壳盖上「没启动」那一页，本页虽是当前页也不能再读、不能改顶栏。
  const active = function () { return host.isActive('emulators'); };
  const view = window.createEmulatorsView({
    esc: host.esc, formatClock: host.formatClock, formatFullTime: host.formatFullTime, formatDuration: host.formatDuration,
    fetchData: function () { return host.data.get('emulators'); },
    isActive: active,
    setTopbar: host.topbar.set,
    renderSidebar: host.renderSidebar,
    // 跳到任务由外壳转给提供它的插件；现在打不开就不显示入口。每次画的时候现查：对方可能比本页起得晚。
    openTask: host.openTask,
    canOpenTask: function () { return host.canOpenTask({ ready: true }); }
  });
  return {
    pages: {
      emulators: {
        topbar: view.renderTopbar,
        topbarClick: function (e) { if (e.target.closest('#topRefreshEmulatorsBtn')) view.load(true); },
        enter: function () { view.load(false); },
        refresh: function () { view.load(true); },
        nav: function () {
          const count = view.badgeCount();
          return { alert: view.hasAlert(), badge: count > 0 ? count : null };
        }
      }
    },
    start: function () {
      setInterval(function () { if (!document.hidden && active()) view.load(false); }, 5000);
      document.addEventListener('visibilitychange', function () { if (!document.hidden && active()) view.load(false); });
    },
    onFocus: function () { if (active()) view.load(false); }
  };
});
