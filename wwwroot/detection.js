// Times are monotonic milliseconds. Samples stay local to this monitoring session.
function createPresenceDetector() {
  let since = null, last = null, reported = false;
  return (person, now) => {
    if (last !== null && now - last >= 5000) {
      since = last = null;
      reported = false;
    }
    if (!person) return 0;
    since ??= now;
    last = now;
    if (reported || now - since < 60000) return 0;
    reported = true;
    return Math.min(3600, Math.floor((now - since) / 1000));
  };
}

function createVibrationDetector(mode) {
  // Learn the resting gravity vector and noise floor over three quiet seconds.
  let start, count = 0, gx = 0, gy = 0, gz = 0, variance = 0, threshold = 0;
  let previous = null, lastHit = -Infinity, lastReport = -Infinity, above = false;
  let movingSince = null, restingSince = null, latched = false;
  return {
    sample(a, now) {
      if (!a || !Number.isFinite(a.x) || !Number.isFinite(a.y) || !Number.isFinite(a.z)) return null;
      if (previous !== null && now - previous < 20) return null;
      if (previous !== null && now - previous > 500) {
        if (!threshold) count = 0;
        movingSince = restingSince = null;
        lastHit = -Infinity;
      }
      previous = now;
      const {x,y,z} = a;
      if (!threshold) {
        if (!count) {
          start = now;
          gx = x; gy = y; gz = z;
          variance = 0;
        }
        count++;
        const delta = Math.hypot(x-gx,y-gy,z-gz);
        gx += (x-gx)/count;
        gy += (y-gy)/count;
        gz += (z-gz)/count;
        variance += delta * delta * (count-1)/count;
        const gravity = Math.hypot(gx,gy,gz);
        if (delta > 1.2 || gravity < 7 || gravity > 12) count = 0;
        if (count < 20 || now - start < 3000) return {ready:false};
        threshold = Math.max(mode === 'door' ? 1.2 : 1.6, 6 * Math.sqrt(variance/count));
      }

      // Includes tilt relative to the mounting position, not distance travelled.
      const level = Math.hypot(x-gx,y-gy,z-gz);
      let triggered = false;
      if (mode === 'door') {
        if (level < threshold * .5) above = false;
        if (!above && level >= threshold) {
          above = true;
          const gap = now - lastHit;
          if (gap >= 250) {
            triggered = gap <= 3000;
            lastHit = now;
          }
        }
      } else if (level >= threshold) {
        restingSince = null;
        movingSince ??= now;
        if (!latched && now - movingSince >= 1000) {
          latched = true;
          triggered = true;
        }
      } else {
        restingSince ??= now;
        if (now - restingSince >= 150) movingSince = null;
        if (now - restingSince >= 1000) latched = false;
      }
      triggered = triggered && now - lastReport >= 30000;
      if (triggered) lastReport = now;
      return {ready:true, level, threshold, triggered};
    }
  };
}
