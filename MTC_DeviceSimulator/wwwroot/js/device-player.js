/**
 * MTC Device Simulator - Real Media Player Engine
 * Supports HLS (via local hls.js), Direct Video (MP4/WebM), Audio (MP3/WAV) and Images
 */
class DeviceMediaPlayer {
  constructor(options) {
    this.videoEl = document.getElementById('videoPlayer');
    this.audioEl = document.getElementById('audioPlayer');
    this.imageEl = document.getElementById('imagePlayer');
    this.visualizerEl = document.getElementById('audioVisualizer');
    this.screenCard = document.getElementById('screenCard');

    this.standbyOverlay = document.getElementById('standbyOverlay');
    this.bufferingOverlay = document.getElementById('bufferingOverlay');
    this.errorOverlay = document.getElementById('errorOverlay');
    this.errorMessageEl = document.getElementById('errorMessage');
    this.autoplayOverlay = document.getElementById('autoplayOverlay');

    this.onEventCallback = options.onEvent || (() => {});
    this.sessionNonce = options.sessionNonce || '';

    this.hls = null;
    this.imageTimer = null;
    this.currentItem = null;
    this.currentBroadcastId = null;
    this.volume = (options.volume || 50) / 100.0;
    this.isMuted = false;

    this.bindMediaEvents();
  }

  setSessionNonce(nonce) {
    this.sessionNonce = nonce;
  }

  setVolume(volPercent) {
    this.volume = Math.max(0, Math.min(100, volPercent)) / 100.0;
    if (this.videoEl) this.videoEl.volume = this.volume;
    if (this.audioEl) this.audioEl.volume = this.volume;
  }

  bindMediaEvents() {
    // Video Events
    this.videoEl.addEventListener('canplay', () => {
      this.hideBuffering();
      this.emitPlayerEvent('canplay', {
        currentTime: this.videoEl.currentTime,
        duration: this.videoEl.duration
      });
    });

    this.videoEl.addEventListener('playing', () => {
      this.hideBuffering();
      this.hideStandby();
      this.emitPlayerEvent('playing', {
        currentTime: this.videoEl.currentTime,
        duration: this.videoEl.duration
      });
    });

    this.videoEl.addEventListener('waiting', () => {
      this.showBuffering();
      this.emitPlayerEvent('buffering', {});
    });

    this.videoEl.addEventListener('timeupdate', () => {
      this.emitPlayerEvent('timeupdate', {
        currentTime: this.videoEl.currentTime,
        duration: this.videoEl.duration
      });
    });

    this.videoEl.addEventListener('ended', () => {
      this.emitPlayerEvent('ended', {
        currentTime: this.videoEl.duration,
        duration: this.videoEl.duration
      });
    });

    this.videoEl.addEventListener('error', (e) => {
      const err = this.videoEl.error;
      const msg = err ? `Video Error Code ${err.code}: ${err.message}` : 'Media decode error';
      this.showError(msg);
      this.emitPlayerEvent('error', {
        errorCode: err ? `MEDIA_ERR_${err.code}` : 'MEDIA_ERR',
        errorMessage: msg
      });
    });

    // Audio Events
    this.audioEl.addEventListener('playing', () => {
      this.hideBuffering();
      this.hideStandby();
      this.emitPlayerEvent('playing', {
        currentTime: this.audioEl.currentTime,
        duration: this.audioEl.duration
      });
    });

    this.audioEl.addEventListener('timeupdate', () => {
      this.emitPlayerEvent('timeupdate', {
        currentTime: this.audioEl.currentTime,
        duration: this.audioEl.duration
      });
    });

    this.audioEl.addEventListener('ended', () => {
      this.emitPlayerEvent('ended', {
        currentTime: this.audioEl.duration,
        duration: this.audioEl.duration
      });
    });

    this.audioEl.addEventListener('error', () => {
      const err = this.audioEl.error;
      const msg = err ? `Audio Error Code ${err.code}: ${err.message}` : 'Audio decode error';
      this.showError(msg);
      this.emitPlayerEvent('error', {
        errorCode: err ? `AUDIO_ERR_${err.code}` : 'AUDIO_ERR',
        errorMessage: msg
      });
    });
  }

  playItem(item, broadcastId) {
    this.stopCurrentMedia();
    this.currentItem = item;
    this.currentBroadcastId = broadcastId;

    const mediaType = (item.mediaType || 'Video').toLowerCase();
    const streamType = (item.streamType || 'HLS').toUpperCase();
    const url = item.playbackUrl;

    this.hideError();
    this.hideStandby();
    this.showBuffering();

    console.log(`[PLAYER] Loading ${mediaType} (${streamType}): ${url}`);

    if (mediaType === 'video') {
      this.playVideo(url, streamType);
    } else if (mediaType === 'audio') {
      this.playAudio(url);
    } else if (mediaType === 'image') {
      this.playImage(url, item.durationSeconds || 10);
    } else {
      // Fallback: try video
      this.playVideo(url, streamType);
    }
  }

  playVideo(url, streamType) {
    this.videoEl.style.display = 'block';
    this.videoEl.volume = this.volume;

    if (streamType === 'HLS') {
      if (typeof Hls !== 'undefined' && Hls.isSupported()) {
        if (this.hls) {
          this.hls.destroy();
        }

        this.hls = new Hls({
          enableWorker: true,
          lowLatencyMode: false
        });

        this.hls.loadSource(url);
        this.hls.attachMedia(this.videoEl);

        this.hls.on(Hls.Events.MANIFEST_PARSED, () => {
          this.attemptPlay(this.videoEl);
        });

        this.hls.on(Hls.Events.ERROR, (event, data) => {
          if (data.fatal) {
            console.error('[HLS FATAL ERROR]', data);
            switch (data.type) {
              case Hls.ErrorTypes.NETWORK_ERROR:
                console.warn('[HLS] Fatal network error encountered, attempting recovery...');
                this.hls.startLoad();
                break;
              case Hls.ErrorTypes.MEDIA_ERROR:
                console.warn('[HLS] Fatal media error encountered, recovering...');
                this.hls.recoverMediaError();
                break;
              default:
                this.hls.destroy();
                this.showError(`HLS Fatal: ${data.details}`);
                this.emitPlayerEvent('error', {
                  errorCode: 'HLS_FATAL',
                  errorMessage: `Fatal HLS error: ${data.details}`
                });
                break;
            }
          }
        });
      } else if (this.videoEl.canPlayType('application/vnd.apple.mpegurl')) {
        // Native HLS (Safari/Edge macOS)
        this.videoEl.src = url;
        this.attemptPlay(this.videoEl);
      } else {
        this.showError('Trình duyệt không hỗ trợ HLS.');
        this.emitPlayerEvent('error', {
          errorCode: 'HLS_NOT_SUPPORTED',
          errorMessage: 'HLS is not supported in this browser'
        });
      }
    } else {
      // Direct MP4 / WebM
      this.videoEl.src = url;
      this.attemptPlay(this.videoEl);
    }
  }

  playAudio(url) {
    this.visualizerEl.style.display = 'flex';
    this.audioEl.src = url;
    this.audioEl.volume = this.volume;
    this.attemptPlay(this.audioEl);
  }

  playImage(url, durationSeconds) {
    this.imageEl.style.display = 'block';
    this.imageEl.src = url;
    this.hideBuffering();
    this.hideStandby();

    this.emitPlayerEvent('playing', {
      currentTime: 0,
      duration: durationSeconds
    });

    const duration = Math.max(2, durationSeconds);
    let elapsed = 0;

    this.imageTimer = setInterval(() => {
      elapsed += 1;
      this.emitPlayerEvent('timeupdate', {
        currentTime: elapsed,
        duration: duration
      });

      if (elapsed >= duration) {
        clearInterval(this.imageTimer);
        this.imageTimer = null;
        this.emitPlayerEvent('ended', {
          currentTime: duration,
          duration: duration
        });
      }
    }, 1000);
  }

  attemptPlay(mediaElement) {
    const playPromise = mediaElement.play();
    if (playPromise !== undefined) {
      playPromise.catch((error) => {
        console.warn('[AUTOPLAY BLOCKED]', error);
        // Autoplay policy prevented playback: mute temporarily or show user prompt
        mediaElement.muted = true;
        mediaElement.play().then(() => {
          this.showAutoplayPrompt();
        }).catch(() => {
          this.showAutoplayPrompt();
        });
      });
    }
  }

  unmuteAndPlay() {
    this.hideAutoplayPrompt();
    if (this.videoEl && this.videoEl.style.display !== 'none') {
      this.videoEl.muted = false;
      this.videoEl.volume = this.volume;
      this.videoEl.play();
    }
    if (this.audioEl && this.audioEl.style.display !== 'none') {
      this.audioEl.muted = false;
      this.audioEl.volume = this.volume;
      this.audioEl.play();
    }
  }

  stopCurrentMedia() {
    if (this.hls) {
      try { this.hls.destroy(); } catch (e) {}
      this.hls = null;
    }

    if (this.imageTimer) {
      clearInterval(this.imageTimer);
      this.imageTimer = null;
    }

    if (this.videoEl) {
      this.videoEl.pause();
      this.videoEl.removeAttribute('src');
      this.videoEl.load();
      this.videoEl.style.display = 'none';
    }

    if (this.audioEl) {
      this.audioEl.pause();
      this.audioEl.removeAttribute('src');
      this.audioEl.load();
    }

    if (this.imageEl) {
      this.imageEl.removeAttribute('src');
      this.imageEl.style.display = 'none';
    }

    if (this.visualizerEl) {
      this.visualizerEl.style.display = 'none';
    }

    this.hideBuffering();
    this.hideError();
    this.hideAutoplayPrompt();
    this.showStandby();
  }

  showStandby() {
    if (this.standbyOverlay) this.standbyOverlay.style.display = 'flex';
  }

  hideStandby() {
    if (this.standbyOverlay) this.standbyOverlay.style.display = 'none';
  }

  showBuffering() {
    if (this.bufferingOverlay) this.bufferingOverlay.style.display = 'flex';
  }

  hideBuffering() {
    if (this.bufferingOverlay) this.bufferingOverlay.style.display = 'none';
  }

  showError(msg) {
    this.hideBuffering();
    if (this.errorOverlay) {
      this.errorOverlay.style.display = 'flex';
      if (this.errorMessageEl) this.errorMessageEl.innerText = msg;
    }
  }

  hideError() {
    if (this.errorOverlay) this.errorOverlay.style.display = 'none';
  }

  showAutoplayPrompt() {
    if (this.autoplayOverlay) this.autoplayOverlay.style.display = 'flex';
  }

  hideAutoplayPrompt() {
    if (this.autoplayOverlay) this.autoplayOverlay.style.display = 'none';
  }

  toggleFullscreen() {
    if (!document.fullscreenElement) {
      if (this.screenCard.requestFullscreen) {
        this.screenCard.requestFullscreen();
      }
    } else {
      if (document.exitFullscreen) {
        document.exitFullscreen();
      }
    }
  }

  emitPlayerEvent(eventType, details) {
    const payload = {
      eventType: eventType,
      broadcastId: this.currentBroadcastId,
      itemIndex: this.currentItem ? this.currentItem.displayOrder - 1 : 0,
      mediaUrl: this.currentItem ? this.currentItem.playbackUrl : '',
      sessionNonce: this.sessionNonce,
      ...details
    };

    this.onEventCallback(payload);

    // Also report to local simulator REST API
    fetch('/api/simulator/player/event', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    }).catch(err => {
      console.warn('[PLAYER EVENT POST ERROR]', err);
    });
  }
}
