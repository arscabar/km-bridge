'use strict';

const el = id => document.getElementById(id);
let currentState = null;
let draftTargets = [];
let dirty = false;

async function api(path, body = null) {
  const opts = body === null
    ? { method: 'GET' }
    : {
        method: 'POST',
        headers: { 'content-type': 'application/json', 'x-km-bridge': '1' },
        body: JSON.stringify(body),
      };
  const res = await fetch(path, opts);
  const data = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(data.error || `요청 실패 (${res.status})`);
  return data;
}

function setMsg(text, isError = false) {
  const m = el('action-msg');
  m.textContent = text;
  m.className = isError ? 'msg error' : 'msg';
}

function renderEngineBadge(engine) {
  const b = el('engine-badge');
  if (!engine?.online) {
    b.textContent = '엔진 미실행';
    b.className = 'badge badge-muted';
    return;
  }
  if (!engine.running) {
    b.textContent = '일시 중지됨';
    b.className = 'badge badge-muted';
    return;
  }
  if (engine.remoteMode && engine.inputBlocked) {
    b.textContent = '수신 PC 입력 실패 · 활성 창과 권한 확인';
    b.className = 'badge badge-err';
    return;
  }
  if (engine.remoteMode) {
    b.textContent = `원격 입력 중 (${engine.activeTarget || ''})`;
    b.className = 'badge badge-active';
    return;
  }
  const anyAlive = Array.isArray(engine.targets) && engine.targets.some(t => t.alive);
  b.textContent = anyAlive ? '연결됨 (대기)' : '상대 PC 미연결';
  b.className = anyAlive ? 'badge badge-ok' : 'badge badge-err';
}

function renderTargets(statusOnly = false) {
  const list = el('targets-list');
  if (!statusOnly) list.innerHTML = '';

  const engineTargets = currentState?.engine?.targets || [];

  draftTargets.forEach((t, idx) => {
    const live = engineTargets.find(x => x.name === t.name && t.ips.some(ip => x.ips?.includes(ip)));
    const badge = document.createElement('span');
    if (!currentState?.engine?.online) {
      badge.className = 'badge badge-muted';
      badge.textContent = '미실행';
    } else if (!currentState.engine.running) {
      badge.className = 'badge badge-muted';
      badge.textContent = '중지됨';
    } else if (live?.isActiveTarget && currentState.engine.remoteMode && currentState.engine.inputBlocked) {
      badge.className = 'badge badge-err';
      badge.textContent = '입력 실패';
    } else if (live?.isActiveTarget && currentState.engine.remoteMode) {
      badge.className = 'badge badge-active';
      badge.textContent = `입력 중 (${live.activeIp})`;
    } else if (live?.alive) {
      badge.className = 'badge badge-ok';
      badge.textContent = `연결됨 (${live.activeIp})`;
    } else {
      badge.className = 'badge badge-err';
      badge.textContent = '미연결';
    }

    if (statusOnly) {
      list.children[idx]?.querySelector('.target-top .badge')?.replaceWith(badge);
      return;
    }
    const wrap = document.createElement('div');
    wrap.className = 'target-item';
    wrap.innerHTML = `
      <div class="target-top">
        <strong>대상 #${idx + 1}</strong>
        <div class="btn-row"></div>
      </div>
      <div class="target-fields">
        <label>이름
          <input type="text" data-k="name" value="${escapeHtml(t.name)}" placeholder="B-PC">
        </label>
        <label>우선 IP (사내망)
          <input type="text" data-k="ip1" value="${escapeHtml(t.ips[0] || '')}" placeholder="192.168.0.10">
        </label>
        <label>폴백 IP (Tailscale)
          <input type="text" data-k="ip2" value="${escapeHtml(t.ips[1] || '')}" placeholder="100.64.0.2">
        </label>
        <label>BT 마우스 이름
          <input type="text" data-k="btName" value="${escapeHtml(t.btName || 'M1300Q')}" placeholder="M1300Q">
        </label>
      </div>
    `;

    const topBtns = wrap.querySelector('.target-top .btn-row');
    topBtns.appendChild(badge);
    if (draftTargets.length > 1) {
      const delBtn = document.createElement('button');
      delBtn.type = 'button';
      delBtn.className = 'danger';
      delBtn.textContent = '삭제';
      delBtn.onclick = () => {
        draftTargets.splice(idx, 1);
        dirty = true;
        renderTargets();
      };
      topBtns.appendChild(delBtn);
    }

    wrap.querySelectorAll('input').forEach(inp => {
      inp.addEventListener('input', () => {
        dirty = true;
        const k = inp.dataset.k;
        if (k === 'name') t.name = inp.value;
        else if (k === 'btName') t.btName = inp.value;
        else if (k === 'ip1' || k === 'ip2') {
          const i1 = wrap.querySelector('[data-k="ip1"]').value.trim();
          const i2 = wrap.querySelector('[data-k="ip2"]').value.trim();
          t.ips = [i1, i2].filter(Boolean);
        }
      });
    });

    list.appendChild(wrap);
  });
}

function renderSnippets() {
  const box = el('client-snippets');
  box.innerHTML = '';
  const selfIps = currentState?.self?.recommendedIps || [];
  const port = Number(el('inp-port').value) || 49150;

  draftTargets.forEach(t => {
    const safe = (t.name || 'Client').replace(/[<>:"/\\|?*]+/g, '-').trim() || 'Client';
    const jsonText = JSON.stringify({
      Role: 'client',
      PeerIps: selfIps,
      Port: port,
      BtName: t.btName || el('inp-bt').value || 'M1300Q',
    }, null, 2);
    const fwCmd = `New-NetFirewallRule -DisplayName "KmBridge UDP" -Direction Inbound -Protocol UDP -LocalPort ${port} -Action Allow`;

    const card = document.createElement('div');
    card.className = 'snippet-box';
    card.innerHTML = `
      <div class="card-head">
        <strong>${escapeHtml(t.name || safe)}</strong>
        <div class="btn-row">
          <button type="button" data-act="open">폴더 열기</button>
          <button type="button" data-act="fw">방화벽 명령 복사</button>
        </div>
      </div>
      <span class="mono muted">폴더: ${escapeHtml(currentState?.deployRoot || '')}\\${escapeHtml(safe)}</span>
      <pre>${escapeHtml(jsonText)}</pre>
    `;
    card.querySelector('[data-act="open"]').onclick = async () => {
      try {
        const res = await api('/api/open-deploy', { name: safe });
        setMsg(`탐색기에서 열었습니다: ${res.dir}`);
      } catch (err) {
        setMsg(err.message, true);
      }
    };
    card.querySelector('[data-act="fw"]').onclick = async () => {
      await navigator.clipboard.writeText(fwCmd);
      setMsg(`${t.name} 방화벽 PowerShell 명령어를 복사했습니다.`);
    };
    box.appendChild(card);
  });
}

function escapeHtml(s) {
  return String(s).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}

let refreshId = 0;
async function refresh(forceDraft = false) {
  const id = ++refreshId;
  try {
    const st = await api('/api/state');
    if (id !== refreshId) return;
    const editing = el('targets-list').contains(document.activeElement);
    const keepDraft = !forceDraft && (dirty || editing);
    currentState = st;

    el('self-host').textContent = st.self.hostname;
    el('self-lan').textContent = st.self.lanIps.length ? st.self.lanIps.join(', ') : '없음';
    el('self-ts').textContent = st.self.tailscaleIps.length ? st.self.tailscaleIps.join(', ') : '없음';
    el('deploy-root').textContent = st.deployRoot;

    el('autostart-state').textContent = st.autostart.registered
      ? `등록됨 (${st.autostart.state})`
      : '미등록';
    if (!keepDraft) {
      el('chk-autostart').checked = Boolean(st.autostart.registered);
      el('inp-port').value = st.config.port || 49150;
      el('inp-bt').value = st.config.btName || 'M1300Q';
      draftTargets = (st.config.targets && st.config.targets.length)
        ? st.config.targets.map(t => ({ name: t.name, ips: [...t.ips], btName: t.btName }))
        : [{ name: 'B-PC', ips: ['', ''], btName: 'M1300Q' }];
      dirty = false;
    }

    renderEngineBadge(st.engine);
    el('btn-start').disabled = Boolean(st.engine?.online && st.engine?.running);
    el('btn-stop').disabled = !st.engine?.online || !st.engine?.running;
    el('btn-release').disabled = !st.engine?.online || !st.engine?.remoteMode;

    renderTargets(keepDraft);
    renderSnippets();
  } catch (err) {
    setMsg(err.message, true);
  }
}

el('btn-refresh').onclick = () => refresh(true);
el('btn-open-root').onclick = async () => {
  try {
    const res = await api('/api/open-deploy', {});
    setMsg(`탐색기에서 열었습니다: ${res.dir}`);
  } catch (err) {
    setMsg(err.message, true);
  }
};
el('btn-add-target').onclick = () => {
  dirty = true;
  const nextName = `${String.fromCharCode(66 + draftTargets.length)}-PC`;
  draftTargets.push({ name: nextName, ips: ['', ''], btName: el('inp-bt').value || 'M1300Q' });
  renderTargets();
  renderSnippets();
};

el('btn-apply').onclick = async () => {
  try {
    setMsg('적용 중...');
    await api('/api/apply', {
      port: Number(el('inp-port').value) || 49150,
      btName: el('inp-bt').value.trim() || 'M1300Q',
      targets: draftTargets,
    });
    dirty = false;
    setMsg('설정을 저장하고 KmBridge에 적용했습니다.');
    await refresh(true);
  } catch (err) {
    setMsg(err.message, true);
  }
};

el('btn-autostart-apply').onclick = async () => {
  try {
    const enabled = el('chk-autostart').checked;
    setMsg('작업 스케줄러 적용 중...');
    await api('/api/autostart', { enabled });
    setMsg(enabled ? '작업 스케줄러(KmBridge-Host)를 등록했습니다.' : '작업 스케줄러를 해제했습니다.');
    await refresh(false);
  } catch (err) {
    setMsg(err.message, true);
  }
};

el('btn-firewall').onclick = async () => {
  try {
    const res = await api('/api/firewall', {});
    setMsg(`UDP ${res.port} / 파일 TCP ${res.filePort} 방화벽 인바운드 규칙을 추가했습니다.`);
  } catch (err) {
    setMsg(`방화벽 추가 실패 (관리자 권한 필요할 수 있음): ${err.message}`, true);
  }
};

el('btn-start').onclick = async () => {
  try { await api('/api/engine', { action: 'start' }); await refresh(false); }
  catch (err) { setMsg(err.message, true); }
};
el('btn-stop').onclick = async () => {
  try { await api('/api/engine', { action: 'stop' }); await refresh(false); }
  catch (err) { setMsg(err.message, true); }
};
el('btn-release').onclick = async () => {
  try { await api('/api/engine', { action: 'release' }); await refresh(false); }
  catch (err) { setMsg(err.message, true); }
};

refresh(true);
setInterval(() => refresh(false), 2000);
