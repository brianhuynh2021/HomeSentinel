// Compare only the selected rectangle. Discount lighting changes shared across the frame.
function createPlacementMeter(width, height) {
  const previous = new Uint8Array(width * height);
  const current = new Uint8Array(width * height);
  let initialized = false;
  const segments = new Uint16Array(3);
  return (pixels, area) => {
    let drift = 0;
    for (let i = 0; i < current.length; i++) {
      const p = i * 4;
      current[i] = (pixels[p] + 2 * pixels[p + 1] + pixels[p + 2]) >> 2;
      drift += current[i] - previous[i];
    }
    drift /= current.length;
    const left = Math.floor(area.x * width),
      top = Math.floor(area.y * height);
    const right = Math.min(width, Math.round((area.x + area.w) * width));
    const bottom = Math.min(height, Math.round((area.y + area.h) * height));
    segments.fill(0);
    let total = 0,
      sum = 0,
      changed = 0;
    for (let y = top; y < bottom; y++) {
      for (let x = left; x < right; x++) {
        const i = y * width + x;
        sum += current[i];
        total++;
        const delta = current[i] - previous[i];
        if (initialized && Math.abs(delta) > 30 && Math.abs(delta - drift) > 30) {
          changed++;
          segments[Math.floor((3 * (x - left)) / (right - left))]++;
        }
      }
    }
    previous.set(current);
    initialized = true;
    const mean = sum / total;
    // Require 15% in a tight crop, capped at 5% of the full frame
    // so a smaller subject can still trigger a wide view.
    const moved = changed > Math.min(0.15 * total, 0.05 * current.length);
    // Thirds of the selected image, never a claim of physical coverage.
    let hitMask = 0;
    if (moved) for (let i = 0; i < 3; i++) if (segments[i] > total * 0.025) hitMask |= 1 << i;
    return {
      hitMask,
      mean,
      moved,
      light: mean < 40 ? 'dark' : mean > 225 ? 'bright' : 'normal',
      changed: changed / total,
    };
  };
}

// Compare coarse contrast, not absolute exposure. Keep only a 8x6 grid in memory.
// A scene change can be caused by something other than a moved camera.
function createSceneWatch() {
  let base = null,
    lit = false,
    darkStart = null,
    changedStart = null,
    previous = null;
  const reset = () => {
    darkStart = changedStart = previous = null;
  };
  function sample(pixels, now, stable) {
    if (!stable) {
      reset();
      return null;
    }
    if (previous !== null && now - previous > 1500) reset();
    previous = now;
    let mean = 0;
    const cells = new Float32Array(48);
    for (let y = 0; y < 60; y++)
      for (let x = 0; x < 80; x++) {
        const p = (y * 80 + x) * 4;
        const value = (pixels[p] + 2 * pixels[p + 1] + pixels[p + 2]) / 4;
        cells[Math.floor(y / 10) * 8 + Math.floor(x / 10)] += value / 100;
        mean += value / 4800;
      }
    if (mean >= 40 && mean < 220) lit = true;
    if (mean < 8 && lit) {
      changedStart = null;
      darkStart ??= now;
      return now - darkStart >= 4000 ? 'camera_obstructed' : null;
    }
    darkStart = null;
    if (mean < 40 || mean > 220) {
      changedStart = null;
      return null;
    }
    let contrast = 0;
    for (let i = 0; i < 48; i++) {
      cells[i] -= mean;
      contrast += Math.abs(cells[i]);
    }
    if (!base && contrast > 48 * 16) base = cells;
    let changed = 0;
    if (base) for (let i = 0; i < 48; i++) if (Math.abs(cells[i] - base[i]) > 32) changed++;
    if (changed < 32 || contrast < 48 * 12) {
      changedStart = null;
      return null;
    }
    changedStart ??= now;
    return now - changedStart >= 4000 ? 'camera_moved' : null;
  }
  return { sample, reset };
}

function clipAsset(rect, area) {
  const x = Math.max(rect.x, area.x),
    y = Math.max(rect.y, area.y);
  const w = Math.min(rect.x + rect.w, area.x + area.w) - x;
  const h = Math.min(rect.y + rect.h, area.y + area.h) - y;
  return w >= 0.08 && h >= 0.08 ? { x, y, w, h } : null;
}
