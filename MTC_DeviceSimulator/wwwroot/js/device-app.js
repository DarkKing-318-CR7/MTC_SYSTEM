/**
 * MTC Device Simulator - UI & State Controller
 */
(function() {
  let player = null;
  let sessionNonce = '';
  let eventSource = null;
  let currentLogs = [];
  let logFilter = 'ALL';

  // DOM Elements
  const deviceCodeEl = document.getElementById('statusDeviceCode');
  const deviceIdEl = document.getElementById('statusDeviceId');
  const connBadgeEl = document.getElementById('statusConnBadge');
  const connTextEl = document.getElementById('statusConnText');
  const playBadgeEl = document.getElementById('statusPlayBadge');
  const playTextEl = document.getElementById('statusPlayText');
  const lastHeartbeatEl = document.getElementById('statusLastHeartbeat');
  const tokenExpiryEl = document.getElementById('statusTokenExpiry');
  const volumeDisplayEl = document.getElementById('statusVolume');
  const reconnectCountEl = document.getElementById('statusReconnectCount');
  const backendUrlEl = document.getElementById('statusBackendUrl');

  // Broadcast Info Elements
  const brdNameEl = document.getElementById('brdName');
  const brdCodeEl = document.getElementById('brdCode');
  const brdMediaEl = document.getElementById('brdMedia');
  const brdPlaylistEl = document.getElementById('brdPlaylist');
  const brdPlayModeEl = document.getElementById('brdPlayMode');
  const brdStatusEl = document.getElementById('brdStatus');
  const brdProgressBar = document.getElementById('brdProgressBar');
  const brdTimeElapsed = document.getElementById('brdTimeElapsed');
  const brdTimeTotal = document.getElementById('brdTimeTotal');

  // Form Elements
  const inputDeviceCode = document.getElementById('inputDeviceCode');
  const inputOtp = document.getElementById('inputOtp');
  const inputQrToken = document.getElementById('inputQrToken');
  const inputBackendUrl = document.getElementById('inputBackendUrl');

  // Telemetry Inputs
  const inputVolSlider = document.getElementById('inputVolSlider');
  const volValueDisplay = document.getElementById('volValueDisplay');
  const inputIp = document.getElementById('inputIp');
  const inputLat = document.getElementById('inputLat');
  const inputLng = document.getElementById('inputLng');
  const inputAddress = document.getElementById('inputAddress');
  const inputHbInterval = document.getElementById('inputHbInterval');

  // Log Elements
  const logBox = document.getElementById('logBox');
  const logFilterSelect = document.getElementById('logFilterSelect');

  // Initialize
  window.addEventListener('DOMContentLoaded', async () => {
    // 1. Initialize Player
    player = new DeviceMediaPlayer({
      volume: 50,
      onEvent: (evt) => {
        // UI updates on player events
        if (evt.eventType === 'timeupdate') {
          updateProgressBar(evt.currentTime, evt.duration);
        }
      }
    });
    window.devicePlayer = player;
    window.getSessionNonce = () => sessionNonce;

    // Fullscreen and Unmute bindings
    document.getElementById('btnFullscreen')?.addEventListener('click', () => player.toggleFullscreen());
    document.getElementById('btnUnmutePrompt')?.addEventListener('click', () => player.unmuteAndPlay());

    // 2. Fetch initial state
    await fetchInitialState();

    // 3. Connect EventSource (SSE)
    initSseConnection();

    // 4. Bind Action Buttons
    bindFormActions();
  });

  async function fetchInitialState() {
    try {
      const res = await fetch('/api/simulator/state');
      if (!res.ok) return;
      const state = await res.json();
      applyState(state);

      // Load initial logs
      const logRes = await fetch('/api/simulator/logs?count=100');
      if (logRes.ok) {
        const logs = await logRes.json();
        logs.forEach(l => appendLog(l, false));
        renderLogs();
      }
    } catch (err) {
      console.error('[INIT ERROR]', err);
    }
  }

  function initSseConnection() {
    if (eventSource) eventSource.close();

    eventSource = new EventSource('/api/simulator/events');

    eventSource.addEventListener('state_update', (e) => {
      try {
        const state = JSON.parse(e.data);
        applyState(state);
      } catch (err) {}
    });

    eventSource.addEventListener('broadcast_start', (e) => {
      try {
        const state = JSON.parse(e.data);
        applyBroadcastState(state);
        if (state && state.items && state.items.length > 0) {
          player.playItem(state.items[0], state.broadcastId);
        }
      } catch (err) {}
    });

    eventSource.addEventListener('next_item', (e) => {
      try {
        const state = JSON.parse(e.data);
        applyBroadcastState(state);
        if (state && state.items && state.currentItemIndex < state.items.length) {
          player.playItem(state.items[state.currentItemIndex], state.broadcastId);
        }
      } catch (err) {}
    });

    eventSource.addEventListener('broadcast_stop', () => {
      player.stopCurrentMedia();
      clearBroadcastCard();
    });

    eventSource.addEventListener('broadcast_complete', () => {
      player.stopCurrentMedia();
      brdStatusEl.innerText = 'Completed';
    });

    eventSource.addEventListener('volume_change', (e) => {
      try {
        const data = JSON.parse(e.data);
        if (typeof data.volume === 'number') {
          player.setVolume(data.volume);
          inputVolSlider.value = data.volume;
          volValueDisplay.innerText = `${data.volume}%`;
          volumeDisplayEl.innerText = `${data.volume}%`;
        }
      } catch (err) {}
    });

    eventSource.addEventListener('log_entry', (e) => {
      try {
        const log = JSON.parse(e.data);
        appendLog(log, true);
      } catch (err) {}
    });

    eventSource.onerror = () => {
      console.warn('[SSE] EventSource disconnected, retrying...');
    };
  }

  function applyState(state) {
    if (!state) return;

    sessionNonce = state.sessionNonce || '';
    if (player) player.setSessionNonce(sessionNonce);

    // Status Header
    deviceCodeEl.innerText = state.deviceCode || '(Chưa cấu hình)';
    deviceIdEl.innerText = state.deviceId ? `${state.deviceId.substring(0, 8)}...` : '(Chưa kích hoạt)';

    // Connection badge
    connBadgeEl.className = 'badge';
    if (state.connectionStatus === 'Đang kết nối') {
      connBadgeEl.classList.add('badge-connected');
    } else if (state.connectionStatus === 'Đang kết nối lại') {
      connBadgeEl.classList.add('badge-reconnecting');
    } else {
      connBadgeEl.classList.add('badge-disconnected');
    }
    connTextEl.innerText = state.connectionStatus;

    // Play status badge
    playBadgeEl.className = 'badge';
    if (state.playStatus === 'Đang phát bản tin') {
      playBadgeEl.classList.add('badge-play-active');
    } else {
      playBadgeEl.classList.add('badge-play-idle');
    }
    playTextEl.innerText = state.playStatus;

    // Last Heartbeat
    if (state.lastHeartbeatAt) {
      const d = new Date(state.lastHeartbeatAt);
      lastHeartbeatEl.innerText = d.toLocaleTimeString();
    } else {
      lastHeartbeatEl.innerText = 'Chưa gửi';
    }

    // Token Expiry (safe timestamp only)
    if (state.tokenExpiresAt) {
      const d = new Date(state.tokenExpiresAt);
      tokenExpiryEl.innerText = d.toLocaleTimeString();
    } else {
      tokenExpiryEl.innerText = 'Không khả dụng';
    }

    volumeDisplayEl.innerText = `${state.volume}%`;
    reconnectCountEl.innerText = state.reconnectCount || 0;
    backendUrlEl.innerText = state.backendUrl || '';

    // Form inputs sync (if not modified by user)
    if (inputDeviceCode && !inputDeviceCode.value) inputDeviceCode.value = state.deviceCode || '';
    if (inputBackendUrl && !inputBackendUrl.value) inputBackendUrl.value = state.backendUrl || '';

    // Telemetry inputs sync
    if (state.telemetry) {
      inputVolSlider.value = state.telemetry.volume;
      volValueDisplay.innerText = `${state.telemetry.volume}%`;
      inputIp.value = state.telemetry.ipAddress || '';
      inputLat.value = state.telemetry.latitude || '';
      inputLng.value = state.telemetry.longitude || '';
      inputAddress.value = state.telemetry.installationAddress || '';
      inputHbInterval.value = state.telemetry.heartbeatSeconds || 20;
    }

    // Current broadcast
    if (state.currentBroadcast) {
      applyBroadcastState(state.currentBroadcast);
    }
  }

  function applyBroadcastState(b) {
    if (!b) return;
    brdNameEl.innerText = b.broadcastName || '(Không có tên)';
    brdCodeEl.innerText = b.broadcastCode || 'N/A';
    brdMediaEl.innerText = `${b.currentMediaName} (${b.currentMediaType} - ${b.currentStreamType})`;
    brdPlaylistEl.innerText = `${b.currentItemIndex + 1} / ${b.totalItems}`;
    brdPlayModeEl.innerText = b.playMode || 'Theo thứ tự';
    brdStatusEl.innerText = b.playerStatus || 'Idle';
  }

  function clearBroadcastCard() {
    brdNameEl.innerText = 'Đang chờ bản tin...';
    brdCodeEl.innerText = '—';
    brdMediaEl.innerText = '—';
    brdPlaylistEl.innerText = '0 / 0';
    brdPlayModeEl.innerText = '—';
    brdStatusEl.innerText = 'Idle';
    brdProgressBar.style.width = '0%';
    brdTimeElapsed.innerText = '00:00';
    brdTimeTotal.innerText = '00:00';
  }

  function updateProgressBar(currentTime, duration) {
    if (!duration || duration <= 0) return;
    const pct = Math.min(100, Math.max(0, (currentTime / duration) * 100));
    brdProgressBar.style.width = `${pct}%`;
    brdTimeElapsed.innerText = formatTime(currentTime);
    brdTimeTotal.innerText = formatTime(duration);
  }

  function formatTime(sec) {
    if (!sec || isNaN(sec)) return '00:00';
    const m = Math.floor(sec / 60);
    const s = Math.floor(sec % 60);
    return `${m.toString().padStart(2, '0')}:${s.toString().padStart(2, '0')}`;
  }

  function bindFormActions() {
    // Slider
    inputVolSlider?.addEventListener('input', () => {
      volValueDisplay.innerText = `${inputVolSlider.value}%`;
    });

    // Activate
    document.getElementById('btnActivate')?.addEventListener('click', async () => {
      const code = inputDeviceCode.value.trim();
      const otp = inputOtp.value.trim();
      const qr = inputQrToken.value.trim();
      const url = inputBackendUrl.value.trim();

      if (!code) {
        alert('Vui lòng nhập Mã thiết bị.');
        return;
      }

      if (!otp && !qr) {
        alert('Vui lòng nhập OTP (6 số) HOẶC QR Token.');
        return;
      }

      if (otp && qr) {
        alert('Chỉ được chọn đúng một loại: OTP hoặc QR Token.');
        return;
      }

      try {
        const res = await fetch('/api/simulator/activate', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            deviceCode: code,
            otp: otp || null,
            qrToken: qr || null,
            backendUrl: url || null,
            sessionNonce: sessionNonce
          })
        });

        // Clear sensitive inputs immediately
        inputOtp.value = '';
        inputQrToken.value = '';

        const data = await res.json();
        if (data.success) {
          applyState(data.state);
        } else {
          alert(`Kích hoạt thất bại: ${data.message}`);
        }
      } catch (err) {
        alert(`Lỗi kết nối: ${err.message}`);
      }
    });

    // Connect
    document.getElementById('btnConnect')?.addEventListener('click', async () => {
      await postAction('/api/simulator/connect');
    });

    // Disconnect
    document.getElementById('btnDisconnect')?.addEventListener('click', async () => {
      await postAction('/api/simulator/disconnect');
    });

    // Reconnect
    document.getElementById('btnReconnect')?.addEventListener('click', async () => {
      await postAction('/api/simulator/reconnect');
    });

    // Clear Session
    document.getElementById('btnClearSession')?.addEventListener('click', async () => {
      if (confirm('Xóa thông tin phiên và ngắt kết nối thiết bị?')) {
        await postAction('/api/simulator/session/clear');
      }
    });

    // Update Telemetry
    document.getElementById('btnUpdateTelemetry')?.addEventListener('click', async () => {
      const payload = {
        volume: parseInt(inputVolSlider.value, 10),
        ipAddress: inputIp.value.trim(),
        latitude: parseFloat(inputLat.value),
        longitude: parseFloat(inputLng.value),
        installationAddress: inputAddress.value.trim(),
        heartbeatSeconds: parseInt(inputHbInterval.value, 10),
        sessionNonce: sessionNonce
      };

      try {
        const res = await fetch('/api/simulator/telemetry', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify(payload)
        });
        const data = await res.json();
        if (data.success) {
          applyState(data.state);
          alert('Đã cập nhật Telemetry và gửi nhịp tim mới!');
        }
      } catch (err) {
        alert(`Lỗi cập nhật: ${err.message}`);
      }
    });

    // Stop Broadcast Button
    document.getElementById('btnStopBroadcast')?.addEventListener('click', async () => {
      player.stopCurrentMedia();
      await postAction('/api/simulator/player/stop');
    });

    // Clear Logs
    document.getElementById('btnClearLogs')?.addEventListener('click', async () => {
      currentLogs = [];
      renderLogs();
      await fetch('/api/simulator/logs/clear', { method: 'POST' });
    });

    // Export Logs (Sanitized)
    document.getElementById('btnExportLogs')?.addEventListener('click', () => {
      const sanitized = currentLogs.map(l => ({
        timestamp: l.timestamp,
        level: l.level,
        category: l.category,
        message: l.message
      }));
      const blob = new Blob([JSON.stringify(sanitized, null, 2)], { type: 'application/json' });
      const url = URL.createObjectURL(blob);
      const a = document.createElement('a');
      a.href = url;
      a.download = `simulator-logs-${Date.now()}.json`;
      a.click();
    });

    // Log Filter
    logFilterSelect?.addEventListener('change', () => {
      logFilter = logFilterSelect.value;
      renderLogs();
    });
  }

  async function postAction(url) {
    try {
      const res = await fetch(url, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ sessionNonce: sessionNonce })
      });
      const data = await res.json();
      if (data.state) applyState(data.state);
    } catch (err) {
      console.error(`Error executing ${url}:`, err);
    }
  }

  function appendLog(log, autoScroll) {
    currentLogs.push(log);
    if (currentLogs.length > 500) currentLogs.shift();
    if (autoScroll) {
      renderLogs();
      logBox.scrollTop = logBox.scrollHeight;
    }
  }

  function renderLogs() {
    if (!logBox) return;
    const filtered = logFilter === 'ALL'
      ? currentLogs
      : currentLogs.filter(l => (l.level || '').toUpperCase() === logFilter);

    logBox.innerHTML = filtered.map(l => {
      const t = l.timestamp ? new Date(l.timestamp).toLocaleTimeString() : '';
      const lvl = l.level || 'INFO';
      return `<div class="log-row">
        <span class="log-time">[${t}]</span>
        <span class="log-${lvl}">[${lvl}]</span>
        <span class="log-cat">[${l.category || 'GEN'}]</span>
        <span class="log-msg">${escapeHtml(l.message)}</span>
      </div>`;
    }).join('');
  }

  function escapeHtml(str) {
    if (!str) return '';
    return str.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
  }
})();
