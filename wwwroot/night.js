'use strict';
// A transition from darkness to light asks for a fresh check. It is never
// sufficient evidence for a motion alert.
function nightExposure() {
  let darkFrames = 0;
  return (mean) => {
    const rose = darkFrames >= 2 && mean > 65;
    darkFrames = mean < 40 ? darkFrames + 1 : 0;
    return rose;
  };
}
function noiseMeter() {
  let base = 0.01,
    count = 0,
    loud = false;
  return (rms) => {
    const above = rms > Math.max(0.07, base * 4);
    const onset = count >= 15 && above && !loud;
    loud = above;
    base += (count++ < 15 ? 0.2 : 0.025) * (rms - base);
    return onset;
  };
}

function createNightGuard(track, paired, readPulse, revoke, fail, wakeCamera) {
  const el = (id) => document.querySelector('#' + id);
  const report = (text) => {
    if (!ended) el('night-info').textContent = text;
  };
  const enabled = el('night-toggle'),
    torch = el('night-torch'),
    mic = el('night-mic');
  const link = el('night-link'),
    ai = el('night-ai'),
    test = el('try-light');
  let sleeping = false,
    pendingReason = '',
    disconnected = false;
  let canLight = !!track.getCapabilities?.().torch && !!track.applyConstraints;
  let ended = false,
    armed = false,
    battery = null,
    mean = null,
    ambient = null;
  let until = 0,
    settle = 0,
    rest = 0,
    lightTimer,
    lightOn = false,
    testing = false;
  let pulse = '',
    polling = false,
    nextPoll = 0,
    latestFrame = -Infinity;
  let microphone,
    sourceContext,
    micTimer,
    micGeneration = 0,
    soundAfter = 0;
  let model = null,
    analyzing = false,
    checks = 0,
    nextCheck = 0,
    initialScan = true,
    nextDayScan = 0,
    seenInFrame = false,
    found = false,
    consecutive = 0;
  let rising = nightExposure(),
    darkAt = null,
    wasLit = false;
  const low = () => battery && !battery.charging && battery.level < 0.15;
  const label = () => {
    el('night-label').textContent = enabled.checked ? 'Bật' : 'Tắt';
  };
  const canArm = () => !ended && !document.hidden && !sleeping && track.readyState !== 'ended';
  torch.disabled = test.disabled = !canLight;
  el('link-choice').hidden = !paired;
  el('torch-guide').textContent = canLight
    ? 'Đèn nghỉ ít nhất 25 giây sau mỗi lần bật.'
    : 'Máy hoặc trình duyệt chưa hỗ trợ điều khiển đèn. Thử camera sau hoặc đèn cảm ứng ngoài.';
  for (const input of [enabled, torch, link, mic, ai]) input.checked = false;
  label();
  if (navigator.getBattery)
    navigator
      .getBattery()
      .then((b) => {
        if (!ended) battery = b;
      })
      .catch(() => {});

  async function turnOff() {
    clearTimeout(lightTimer);
    if (!lightOn) return;
    lightOn = false;
    settle = performance.now() + 1200;
    rising = nightExposure();
    const current = track;
    try {
      await current.applyConstraints({ advanced: [{ torch: false }] });
      if (current === track && !sleeping && current.getSettings?.().torch === true && !ended)
        fail('Đèn vẫn bật. Đã dừng camera.');
    } catch {
      if (!ended && !sleeping && current === track) fail('Không tắt được đèn. Đã dừng camera.');
    }
  }
  function finish() {
    if (armed && !testing && until && !found && checks < 4) report('Đã kết thúc lượt kiểm tra.');
    if (testing)
      report(
        mean < 40
          ? 'Đèn chưa đủ sáng. Đưa máy gần hơn hoặc dùng đèn ngoài.'
          : mean > 225
            ? 'Đèn bị lóa. Tránh hướng vào kính.'
            : 'Vùng đã đủ sáng. Hãy thử đi qua khung hình.',
      );
    testing = false;
    until = 0;
    turnOff();
  }
  function trigger(reason, manual = false, external = false) {
    const now = performance.now();
    if (!canArm() || (!manual && (!armed || !enabled.checked))) return;
    if (now - latestFrame > 1800) {
      if (manual) report('Chờ camera sẵn sàng rồi thử lại.');
      return;
    }
    if (now < rest) {
      if (manual) report('Đèn đang nghỉ. Thử lại sau ' + Math.ceil((rest - now) / 1000) + ' giây.');
      return;
    }
    const useTorch = canLight && (manual || (torch.checked && !external && mean < 40));
    if (manual && (!useTorch || low())) {
      report('Không thể thử đèn. Kiểm tra pin và camera sau.');
      return;
    }
    const illuminate = useTorch && !low();
    testing = manual;
    rest = now + (illuminate ? 30000 : 6000);
    until = now + 5000;
    settle = now + 850;
    consecutive = 0;
    checks = 0;
    nextCheck = settle;
    ambient = mean;
    report(
      reason +
        (illuminate ? ' · Bật đèn 5 giây' : low() ? ' · Pin yếu, bỏ qua đèn' : ' · Đang kiểm tra vùng canh'),
    );
    lightTimer = setTimeout(finish, 5000);
    if (!illuminate) return;
    lightOn = true;
    const current = track;
    current
      .applyConstraints({ advanced: [{ torch: true }] })
      .then(() => {
        if (!lightOn || ended || current !== track)
          current.applyConstraints({ advanced: [{ torch: false }] }).catch(() => {});
        else if (track.getSettings?.().torch === false) {
          testing = false;
          report('Máy chưa bật được đèn. Thử camera sau hoặc dùng đèn ngoài.');
          turnOff();
        }
      })
      .catch(() => {
        if (ended || current !== track || sleeping) return;
        testing = false;
        report('Không bật được đèn. Kiểm tra đèn cảm ứng ngoài.');
        turnOff();
      });
  }
  test.onclick = () => {
    if (!armed) trigger('Thử đèn', true);
  };
  function mute() {
    micGeneration++;
    clearInterval(micTimer);
    microphone?.getTracks().forEach((t) => t.stop());
    microphone = null;
    sourceContext?.close().catch(() => {});
    sourceContext = null;
    mic.checked = false;
  }
  async function listen() {
    const id = ++micGeneration;
    try {
      const audio = new (window.AudioContext || window.webkitAudioContext)();
      sourceContext = audio;
      await audio.resume();
      if (id !== micGeneration) return;
      const stream = await navigator.mediaDevices.getUserMedia({ audio: true, video: false });
      if (id !== micGeneration || !canArm()) {
        stream.getTracks().forEach((t) => t.stop());
        return;
      }
      microphone = stream;
      const meter = audio.createAnalyser();
      meter.fftSize = 2048;
      audio.createMediaStreamSource(stream).connect(meter);
      const buffer = new Float32Array(meter.fftSize),
        onset = noiseMeter();
      stream.getAudioTracks()[0].addEventListener('ended', () => {
        if (id === micGeneration) {
          mute();
          report('Micro bị ngắt. Kiểm tra lại nguồn kích hoạt.');
        }
      });
      micTimer = setInterval(() => {
        meter.getFloatTimeDomainData(buffer);
        let total = 0;
        for (const value of buffer) total += value * value;
        if (onset(Math.sqrt(total / buffer.length)) && performance.now() > soundAfter) {
          if (sleeping) wakeCamera('Tiếng động lớn');
          else if (mean < 40) trigger('Tiếng động lớn');
        }
      }, 50);
      report('Micro đang đo mức âm trên máy. Không ghi âm.');
    } catch {
      if (id === micGeneration) {
        mute();
        report('Không dùng được micro. Camera vẫn hoạt động.');
      }
    }
  }
  enabled.onchange = () => {
    if (!enabled.checked) {
      mute();
      torch.checked = ai.checked = link.checked = false;
      model = null;
      finish();
      report('');
    }
    label();
  };
  for (const input of [torch, mic, link, ai])
    input.onchange = () => {
      if (input.checked) enabled.checked = true;
      label();
      if (input === mic) {
        if (mic.checked) listen();
        else {
          mute();
          report('Đã tắt micro.');
        }
      }
      if (input === ai) {
        model = null;
        if (!ai.checked) {
          report('');
          return;
        }
        report('Đang tải bộ nhận diện người…');
        getPersonDetector()
          .then((value) => {
            if (ended || !ai.checked) return;
            model = value;
            report('AI đã sẵn sàng.');
          })
          .catch(() => {
            if (!ended) {
              ai.checked = false;
              report('Không tải được AI. Vẫn canh chuyển động.');
            }
          });
      }
    };
  async function poll(now) {
    if (!paired || !link.checked || polling || now < nextPoll || (!sleeping && mean >= 40)) return;
    polling = true;
    nextPoll = now + 2500;
    try {
      const response = await readPulse();
      if (ended || !armed) return;
      if (response.status === 401 || response.status === 403) {
        revoke();
        return;
      }
      if (!response.ok) throw new Error();
      const data = await response.json();
      if (ended || !armed) return;
      if (disconnected) report('Đã kết nối lại với máy chủ.');
      disconnected = false;
      if (data.pulse && data.pulse !== pulse) {
        pulse = data.pulse;
        if (performance.now() - now < 4000) {
          if (sleeping) wakeCamera('Cảm biến cùng khu vực');
          else if (mean < 40) trigger('Cảm biến cùng khu vực');
        }
      }
    } catch {
      disconnected = true;
      if (!ended) report('Mất liên kết cảm biến. Kiểm tra kết nối mạng.');
    } finally {
      polling = false;
    }
  }
  const crop = document.createElement('canvas');
  async function checkPerson(video, area, now) {
    if (!model || analyzing || now < nextCheck || checks >= 4) return;
    analyzing = true;
    checks++;
    nextCheck = now + 750;
    const current = until;
    try {
      const w = video.videoWidth,
        h = video.videoHeight;
      crop.width = Math.max(1, Math.round(w * area.w));
      crop.height = Math.max(1, Math.round(h * area.h));
      crop
        .getContext('2d')
        .drawImage(video, w * area.x, h * area.y, w * area.w, h * area.h, 0, 0, crop.width, crop.height);
      const people = await detectPeople(model, crop);
      if (ended || !armed || current !== until || performance.now() > until) return;
      if (!people.length && checks === 4) report('AI chưa thấy người trong lượt kiểm tra.');
      if (people.length) {
        found = true;
        report('AI thấy người trong vùng canh.');
        checks = 4;
      }
    } catch {
      if (!ended) {
        model = null;
        report('AI bị gián đoạn. Vẫn canh chuyển động.');
      }
    } finally {
      crop.width = 0;
      analyzing = false;
    }
  }
  return {
    arm() {
      armed = true;
      found = false;
      rising = nightExposure();
      report([ai.checked ? (model ? 'AI đã sẵn sàng' : 'Đang tải AI…') : '', link.checked ? 'Chờ cảm biến cùng khu vực' : '', microphone ? 'Micro đang bật' : '', torch.checked ? 'Đèn tự động' : ''].filter(Boolean).join(' · '));
    },
    hasSource() {
      return !!(
        (paired && link.checked) ||
        (microphone &&
          sourceContext?.state === 'running' &&
          microphone.getAudioTracks()[0]?.readyState === 'live')
      );
    },
    pause() {
      sleeping = true;
      finish();
      pendingReason = '';
      mean = darkAt = null;
      found = wasLit = false;
      consecutive = 0;
      rising = nightExposure();
      report(
        [microphone ? 'Đo mức âm tại máy' : '', paired && link.checked ? 'Chờ cảm biến cùng khu vực' : '']
          .filter(Boolean)
          .join(' · '),
      );
    },
    poll,
    resume(next, reason) {
      track = next;
      canLight = !!track.getCapabilities?.().torch && !!track.applyConstraints;
      sleeping = false;
      pendingReason = reason;
      initialScan = true;
      settle = performance.now() + 500;
    },
    silence() {
      soundAfter = performance.now() + 1500;
    },
    stable(now) {
      return !sleeping && !lightOn && !testing && now >= settle;
    },
    batteryLabel() {
      return battery ? 'Pin ' + Math.round(battery.level * 100) + '%' + (battery.charging ? ' · Đang sạc' : '') : '';
    },
    checkNow() { initialScan = true; },
    personSeen() { return seenInFrame; },
    health() {
      if (low()) return 'low_battery';
      if (sleeping) return 'waiting';
      if (darkAt !== null && wasLit && performance.now() - darkAt > 15000) return 'obstructed';
      const value = lightOn ? ambient : mean;
      return value < 40 ? 'dark' : value > 225 ? 'bright' : 'normal';
    },
    observe(sample, now, video, area) {
      seenInFrame = false;
      latestFrame = now;
      mean = sample.mean;
      if (!lightOn && now >= settle) {
        if (mean < 8) darkAt ??= now;
        else {
          darkAt = null;
          if (mean >= 40) wasLit = true;
        }
      }
      if (low() && lightOn) finish();
      if (!armed || !enabled.checked) return sample.moved && !testing && now >= settle;
      if (pendingReason && now >= settle) {
        const reason = pendingReason;
        pendingReason = '';
        trigger(reason);
        return false;
      }
      if (!lightOn && now >= settle && rising(mean)) {
        trigger('Ánh sáng vừa tăng', false, true);
        return false;
      }
      if (now >= settle) poll(now);
      if (now < settle || testing) return false;
      // A short, rate-limited inference burst also works in daylight without toggling the torch.
      if (model && mean >= 40 && (initialScan || sample.moved) && now >= until && now >= nextDayScan && !low()) {
        initialScan = false;
        checks = 0;
        nextCheck = now;
        until = now + 4000;
        nextDayScan = now + 10000;
      }
      if (now < until) {
        if (model) initialScan = false;
        checkPerson(video, area, now);
      }
      const person = found;
      found = false;
      seenInFrame = person;
      consecutive = sample.moved ? consecutive + 1 : 0;
      if (mean < 40 && consecutive >= 2 && !lightOn) trigger('Chuyển động trong tối');
      return person || sample.moved;
    },
    dispose() {
      ended = true;
      armed = false;
      mute();
      turnOff();
      crop.width = 0;
      el('night-info').textContent = '';
      el('night-settings').open = false;
    },
  };
}
