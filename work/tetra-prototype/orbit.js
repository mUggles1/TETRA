/* Camera projection adapted from AFangTeam/TriBody-Agents, web/orbit.js.
   Copyright (c) 2026 AFangTeam. MIT license in the footer of this HTML. */
(() => {
  'use strict';

  const tau = 2 * Math.PI;
  const vertices = [
    [0, 1, Math.SQRT1_2], [1, 0, -Math.SQRT1_2],
    [-1, 0, -Math.SQRT1_2], [0, -1, Math.SQRT1_2]
  ];
  const edges = [
    [0, 1], [0, 2], [0, 3], [1, 2], [1, 3], [2, 3]
  ];

  const clamp = (value, min, max) => Math.min(max, Math.max(min, value));
  const initialCamera = { ...cameraAxes(.18, .12, -.1), zoom: 1 };
  const origin = [0, 0, 0];
  const ringRadius = 2.36;
  const ringOuterRadius = ringRadius + .042;
  const innerRingRadius = ringRadius - .22;
  const outerHudRadius = ringRadius + .175;
  const ringTilt = 0.23, ringInclination = 0.94;
  const ringCos = Math.cos(ringTilt), ringSin = Math.sin(ringTilt);
  const ringRise = Math.sin(ringInclination), ringDepth = Math.cos(ringInclination);
  // Both the ring and tetrahedron are centered on the origin. Their shared
  // turntable axis is perpendicular to the two basis vectors of the ring.
  const orbitAxis = [-ringSin * ringDepth, ringCos * ringDepth, -ringRise];

  function ringPoint(angle, radius, height = 0) {
    const across = Math.cos(angle) * radius;
    const along = Math.sin(angle) * radius;
    return [
      across * ringCos - along * ringSin * ringRise + orbitAxis[0] * height,
      across * ringSin + along * ringCos * ringRise + orbitAxis[1] * height,
      along * ringDepth + orbitAxis[2] * height
    ];
  }

  const referenceProjection = cameraProjection(initialCamera);
  const ringFitPoints = Array.from({ length: 48 }, (_, i) =>
    referenceProjection(ringPoint(tau * i / 48, ringRadius + .18)));
  const ringSlices = 96;
  const ringShades = Array.from({ length: 6 }, (_, i) => {
    const light = i / 5;
    return {
      face: `rgba(74,110,186,${.020 + light * .048})`,
      side: `rgba(42,66,126,${.048 + light * .096})`,
      inner: `rgba(154,168,236,${.14 + light * .26})`,
      outer: `rgba(126,204,242,${.18 + light * .38})`,
      edge: light > .30 ? `rgba(144,180,242,${light * .24})` : null
    };
  });

  // 电影级 FUI 不对称精密断弧定义（角度归一到 0..1）
  const innerArcs = [[.04, .19], [.29, .39], [.53, .72], [.82, .91]];
  const outerArcs = [[.08, .21], [.35, .44], [.58, .73], [.84, .95]];
  const inArcIntervals = (u, arcs) => {
    const w = ((u % 1) + 1) % 1;
    for (const [s, e] of arcs) {
      if (w >= s && w <= e) return { inside: true, atStart: Math.abs(w - s) < 1 / ringSlices, atEnd: Math.abs(w - e) < 1 / ringSlices };
    }
    return { inside: false, atStart: false, atEnd: false };
  };

  const ringMesh = Array.from({ length: ringSlices + 1 }, (_, i) => {
    const angle = tau * i / ringSlices;
    const isCardinal = i % 24 === 0 && i < ringSlices;
    const isMajorTick = i % 8 === 0 && i < ringSlices;
    const isMinorTick = i % 2 === 0 && i < ringSlices;
    return {
      angle,
      inner: ringPoint(angle, ringRadius - .038),
      outer: ringPoint(angle, ringOuterRadius),
      bevel: ringPoint(angle, ringOuterRadius, -.024),
      tickIn: isMinorTick
        ? ringPoint(angle, ringRadius - (isCardinal ? .115 : isMajorTick ? .082 : .058))
        : null,
      isCardinal,
      isMajorTick,
      astrolabe: ringPoint(angle, innerRingRadius),
      astrolabeCap: ringPoint(angle, innerRingRadius - .036),
      outerHud: ringPoint(angle, outerHudRadius),
      outerHudCap: ringPoint(angle, outerHudRadius + .034)
    };
  });

  // 真实亮星星表（stars.js 注入 TETRA_STAR_CATALOG）：按赤经/赤纬还原天球，B-V 色指数决定星色，视星等决定亮度
  const bvColor = bv => bv < -0.05 ? '#b9d6ff' : bv < 0.3 ? '#e8f0ff' : bv < 0.6 ? '#fff8ee'
    : bv < 1.0 ? '#ffe4bd' : bv < 1.4 ? '#ffc890' : '#ffaa78';
  const starfield = TETRA_STAR_CATALOG.split(';').map((row, i) => {
    const [ra, dec, mag, bv] = row.split(',').map(Number);
    const a = ra * Math.PI / 180, d = dec * Math.PI / 180;
    const tier = mag < 3.4 ? 2 : mag < 4.6 ? 1 : 0;
    return {
      dir: [Math.cos(d) * Math.cos(a), Math.cos(d) * Math.sin(a), Math.sin(d)],
      tier,
      size: clamp(2.5 - mag * .28, 1, 3.3),
      alpha: clamp(1.25 - (mag + 1.5) * .11, .72, 1),
      speed: .55 + signalCell(i, 71, 773) * 1.65,
      phase: signalCell(i, 83, 521) * tau,
      color: bvColor(bv)
    };
  });

  // 真实星座骨架与知名亮星天球单位向量（来自 constellations.js）
  const raDecToDir = (ra, dec) => {
    const a = ra * Math.PI / 180, d = dec * Math.PI / 180;
    return [Math.cos(d) * Math.cos(a), Math.cos(d) * Math.sin(a), Math.sin(d)];
  };
  const constellationData = (typeof TETRA_CONSTELLATIONS !== 'undefined' ? TETRA_CONSTELLATIONS : []).map(item => ({
    name: item.name,
    polylines: item.lines.map(chain => chain.map(([ra, dec]) => raDecToDir(ra, dec)))
  }));
  const namedStarsData = (typeof TETRA_NAMED_STARS !== 'undefined' ? TETRA_NAMED_STARS : []).map(item => ({
    name: item.name,
    con: item.con,
    dir: raDecToDir(item.ra, item.dec)
  }));

  function signalCell(x, y, seed) {
    let n = Math.imul(x + 23, 374761393) ^ Math.imul(y + 71, 668265263) ^ Math.imul(seed, 1442695041);
    n = Math.imul(n ^ (n >>> 13), 1274126177);
    return ((n ^ (n >>> 16)) >>> 0) / 4294967295;
  }

  function signalNoise(x, y, columns, seed) {
    const cellX = Math.floor(x), row = Math.floor(y);
    const column = ((cellX % columns) + columns) % columns;
    const next = (column + 1) % columns;
    const u = x - cellX, v = y - row;
    const sx = u * u * (3 - 2 * u), sy = v * v * (3 - 2 * v);
    const top = signalCell(column, row, seed) * (1 - sx) + signalCell(next, row, seed) * sx;
    const bottom = signalCell(column, row + 1, seed) * (1 - sx) + signalCell(next, row + 1, seed) * sx;
    return top * (1 - sy) + bottom * sy;
  }

  // 局部高能扇区包络：仅在 2-3 个缓慢漂移的扇区浮现平滑波形涟漪，其余弧段保持冷静克制
  function sampleSectorWave(position, time, transmitting) {
    const gateRaw = signalNoise(position * 5 - time * .16, time * .11, 5, 41);
    const gate2 = signalNoise(position * 3 + time * .12, time * .09, 3, 97);
    const combined = gateRaw * .62 + gate2 * .38;
    const threshold = transmitting ? .42 : .54;
    const sector = clamp((combined - threshold) / (1 - threshold), 0, 1);
    const envelope = sector * sector * (3 - 2 * sector);

    const primary = signalNoise(position * 22 - time * .78, time * .32, 22, 115);
    const secondary = signalNoise(position * 34 + time * .64, time * .44, 34, 167);
    const gain = transmitting ? .128 : .086;
    return {
      envelope,
      waveA: envelope * (.016 + primary * gain),
      waveB: envelope * (.010 + secondary * gain * .66),
      sheen: envelope * (.45 + .55 * primary)
    };
  }

  function cameraAxes(yaw, pitch, roll) {
    const sinYaw = Math.sin(yaw), cosYaw = Math.cos(yaw);
    const sinPitch = Math.sin(pitch), cosPitch = Math.cos(pitch);
    const right = [cosYaw, 0, sinYaw], up = [sinYaw * sinPitch, cosPitch, -cosYaw * sinPitch];
    return {
      right: combine(right, up, Math.cos(roll), -Math.sin(roll)),
      up: combine(right, up, Math.sin(roll), Math.cos(roll)),
      depth: [-sinYaw * cosPitch, sinPitch, cosYaw * cosPitch]
    };
  }

  function combine(a, b, wa, wb) {
    return [a[0] * wa + b[0] * wb, a[1] * wa + b[1] * wb, a[2] * wa + b[2] * wb];
  }

  function cameraProjection({ right, up, depth: forward }) {
    return ([x, y, z]) => {
      const depth = x * forward[0] + y * forward[1] + z * forward[2];
      const s = 5 / (5 + depth);
      return {
        x: (x * right[0] + y * right[1] + z * right[2]) * s,
        y: -(x * up[0] + y * up[1] + z * up[2]) * s,
        depth, scale: s
      };
    };
  }

  function viewportFrame(w, h) {
    const cy = h * (w < 700 ? 0.43 : 0.44);
    const railOnLeft = (typeof window !== 'undefined' ? window.innerWidth : w) >= 675;
    const leftSafe = !railOnLeft ? 14 : (w < 1080 ? 82 : 54);
    const rightSafe = !railOnLeft ? 14 : 18;
    const availW = Math.max(96, w - leftSafe - rightSafe);
    const padding = Math.min(48, availW * .085);
    const bottom = Math.min(132, h * .21);
    let scale = Math.min(availW / 4.55, h / 3.04);
    for (const p of ringFitPoints) {
      scale = Math.min(scale, (availW / 2 - padding) / Math.max(.001, Math.abs(p.x)),
        (p.y < 0 ? cy - 16 : h - cy - bottom) / Math.max(.001, Math.abs(p.y)));
    }
    return { cx: leftSafe + availW / 2, cy, scale: Math.max(.01, scale) };
  }

  function projection(frame, camera) {
    const cameraPoint = cameraProjection(camera);
    const scale = frame.scale * camera.zoom;
    return vertex => {
      const p = cameraPoint(vertex);
      return { x: frame.cx + p.x * scale, y: frame.cy + p.y * scale, depth: p.depth, scale: p.scale * scale };
    };
  }

  function systemRotation(angle) {
    const [u, v, w] = orbitAxis;
    const sin = Math.sin(angle), cos = Math.cos(angle);
    return ([x, y, z]) => {
      const along = (u * x + v * y + w * z) * (1 - cos);
      return [
        x * cos + (v * z - w * y) * sin + u * along,
        y * cos + (w * x - u * z) * sin + v * along,
        z * cos + (u * y - v * x) * sin + w * along
      ];
    };
  }

  function turnCamera(camera, dx, dy) {
    const horizontal = -dx * .009, vertical = -dy * .008;
    const { right, up, depth } = camera;
    const side = Math.cos(horizontal), across = Math.sin(horizontal);
    const lift = Math.cos(vertical), rise = Math.sin(vertical);
    const swing = combine(depth, right, side, -across);
    camera.right = combine(right, depth, side, across);
    camera.up = combine(up, swing, lift, -rise);
    camera.depth = combine(up, swing, rise, lift);
  }

  function point(ctx, x, y, radius, color) {
    ctx.fillStyle = color;
    ctx.beginPath();
    ctx.arc(x, y, radius, 0, tau);
    ctx.fill();
  }

  function line(ctx, a, b, color, width) {
    ctx.beginPath();
    ctx.moveTo(a.x, a.y);
    ctx.lineTo(b.x, b.y);
    ctx.strokeStyle = color;
    ctx.lineWidth = width;
    ctx.stroke();
  }

  function ellipse(ctx, x, y, rx, ry, roll, color, width) {
    ctx.strokeStyle = color;
    ctx.lineWidth = width;
    ctx.beginPath();
    ctx.ellipse(x, y, rx, ry, roll, 0, tau);
    ctx.stroke();
  }

  function halo(color) {
    const texture = document.createElement('canvas');
    texture.width = texture.height = 160;
    const ctx = texture.getContext('2d');
    const gradient = ctx.createRadialGradient(80, 80, 10, 80, 80, 80);
    gradient.addColorStop(0, color + '96');
    gradient.addColorStop(0.32, color + '44');
    gradient.addColorStop(0.65, color + '14');
    gradient.addColorStop(1, color + '00');
    point(ctx, 80, 80, 80, gradient);
    return texture;
  }

  function coreNebula() {
    const texture = document.createElement('canvas');
    texture.width = texture.height = 256;
    const ctx = texture.getContext('2d');
    const g = ctx.createRadialGradient(128, 128, 0, 128, 128, 128);
    g.addColorStop(0, 'rgba(138, 120, 246, 0.14)');
    g.addColorStop(0.42, 'rgba(72, 138, 224, 0.065)');
    g.addColorStop(1, 'rgba(8, 12, 24, 0)');
    point(ctx, 128, 128, 128, g);
    return texture;
  }

  function labelPenalty(rect, occupied, points) {
    let penalty = 0;
    for (const other of occupied) {
      const overlapX = Math.max(0, Math.min(rect.x + rect.w, other.x + other.w + 5) - Math.max(rect.x, other.x - 5));
      const overlapY = Math.max(0, Math.min(rect.y + rect.h, other.y + other.h + 5) - Math.max(rect.y, other.y - 5));
      penalty += overlapX * overlapY * .13;
    }
    for (const sphere of points) {
      const dx = sphere.x - clamp(sphere.x, rect.x, rect.x + rect.w);
      const dy = sphere.y - clamp(sphere.y, rect.y, rect.y + rect.h);
      const penetration = Math.max(0, sphere.r + 5 - Math.hypot(dx, dy));
      penalty += penetration * 6;
    }
    return penalty;
  }

  function positionLabels(nodes, points, width, height, time, reducedMotion) {
    const occupied = [];
    const railOnLeft = (typeof window !== 'undefined' ? window.innerWidth : width) >= 675;
    const pad = railOnLeft ? 84 : 9;
    for (const p of points) {
      const node = nodes[p.index];
      const outside = p.x + p.r < 0 || p.x - p.r > width || p.y + p.r < 0 || p.y - p.r > height;
      if (node.el.hidden !== outside) {
        node.el.hidden = outside;
        node.anchor = undefined;
        node.pending = node.transition = null;
      }
      if (outside) continue;
      const w = node.width || 97, h = node.height || 52;
      const maxX = Math.max(pad, width - w - 10);
      const maxY = Math.max(8, height - h - 80);
      const sides = [p.r + 12, -p.r - w - 12];
      if (p.index === 2) sides.reverse();
      const offsets = [
        [sides[0], -h / 2], [-w / 2, p.r + 10],
        [sides[1], -h / 2], [-w / 2, -p.r - h - 10]
      ];
      const candidates = offsets.map(([dx, dy], index) => {
        const x = clamp(p.x + dx, pad, maxX), y = clamp(p.y + dy, 8, maxY);
        const rect = { x, y, w, h };
        return {
          x, y, index,
          score: labelPenalty(rect, occupied, points) + index * 11 +
            (Math.abs(x - p.x - dx) + Math.abs(y - p.y - dy)) * .65
        };
      });
      const best = candidates.reduce((first, second) => first.score <= second.score ? first : second);
      if (node.anchor === undefined) node.anchor = best.index;
      const current = candidates[node.anchor];
      // Keep a label on its current side through marginal changes in clearance.
      if (best.index !== node.anchor && best.score + 24 < current.score) {
        if (node.pending !== best.index) {
          node.pending = best.index;
          node.pendingSince = time;
        }
        if (reducedMotion || time - node.pendingSince >= 120) {
          node.anchor = best.index;
          node.transition = reducedMotion ? null : { dx: node.dx, dy: node.dy, start: time };
          node.pending = null;
        }
      } else node.pending = null;
      const goal = candidates[node.anchor];
      let { x, y } = goal;
      const transition = node.transition;
      if (transition) {
        const progress = clamp((time - transition.start) / 240, 0, 1);
        const eased = progress * progress * (3 - 2 * progress);
        x = clamp(p.x + transition.dx * (1 - eased) + (goal.x - p.x) * eased, pad, maxX);
        y = clamp(p.y + transition.dy * (1 - eased) + (goal.y - p.y) * eased, 8, maxY);
        if (progress === 1) node.transition = null;
      }
      node.dx = x - p.x;
      node.dy = y - p.y;
      occupied.push({ x, y, w, h });
      const transform = `translate3d(${x.toFixed(2)}px,${y.toFixed(2)}px,0)`;
      if (node.transform !== transform) {
        node.transform = transform;
        node.el.style.transform = transform;
      }
    }
  }

  function createOrbit(canvas, labelElements, agents, onPick) {
    const ctx = canvas.getContext('2d');
    const colors = agents.map(agent => agent.color);
    const textures = colors.map((color, index) => createTetraPlanetMaterial(index, color));
    const dustRing = createTetraDustRing();
    const halos = colors.map(halo);
    const nebula = coreNebula();
    const labels = labelElements.map(el => ({ el }));
    const camera = { ...initialCamera };
    const workspace = canvas.closest('.content');
    const motionPreference = matchMedia('(prefers-reduced-motion: reduce)');
    let reducedMotion = motionPreference.matches;
    let hostPaused = false, windowActive = document.hasFocus(), busy = false;
    let modalOpen = Boolean(document.querySelector('dialog[open]'));
    let nextFrameAt = 0;
    let waveTime = -Infinity, waveActive = false, signals = [];
    let starTime = -Infinity, starCamera = null, starWidth = 0, starHeight = 0;
    const visibleStars = [];
    let visibleCount = 0;
    let width = 0, height = 0, dpr = 1;
    let viewport, view, viewTransition = null, cameraReset = null;
    let orbitAngle = 0, focused = false, reading = false;
    let selected = -1, hovered = -1, dotHovered = false, activeFlows = [], points = [], pointer = null;
    let focusTarget = -1;
    let dotAngle = 0.68, dotState = null;
    let frameRequest = 0, lastTime = 0, clock = 0, surfaceClock = 0;
    const shootingStars = [];
    let nextMeteorAt = 2400;
    let meteorBurstRemaining = 0, nextBurstAt = 0;
    let constellationsEnabled = false;
    try { constellationsEnabled = localStorage.getItem('tetra-constellations') === '1'; } catch { /* ignore */ }
    let hoverPointer = null;

    function normalizeVec(v) {
      const len = Math.hypot(v[0], v[1], v[2]) || 1;
      return [v[0] / len, v[1] / len, v[2] / len];
    }

    function crossVec(a, b) {
      return [
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0]
      ];
    }

    function hitDotAt(clientX, clientY) {
      if (!dotState || !dotState.clickable) return false;
      const rect = canvas.getBoundingClientRect();
      const x = clientX - rect.left, y = clientY - rect.top;
      return Math.hypot(x - dotState.x, y - dotState.y) <= Math.max(dotState.r + 11, 18);
    }

    function hitPlanetAt(clientX, clientY) {
      const rect = canvas.getBoundingClientRect();
      const x = clientX - rect.left, y = clientY - rect.top;
      return [...points].sort((a, b) => a.depth - b.depth)
        .find(p => Math.hypot(x - p.x, y - p.y) <= p.r * 1.14) ?? null;
    }

    function syncCursor() {
      if (pointer?.moved) canvas.style.cursor = 'grabbing';
      else if (dotHovered || hovered >= 0) canvas.style.cursor = 'pointer';
      else canvas.style.cursor = 'grab';
    }

    function resetCamera() {
      if (reducedMotion) {
        camera.right = [...initialCamera.right];
        camera.up = [...initialCamera.up];
        camera.depth = [...initialCamera.depth];
        camera.zoom = initialCamera.zoom;
        cameraReset = null;
        request();
        return;
      }
      cameraReset = {
        from: {
          right: [...camera.right],
          up: [...camera.up],
          depth: [...camera.depth],
          zoom: camera.zoom
        },
        start: clock
      };
      request();
    }

    const labelObserver = new ResizeObserver(entries => {
      for (const entry of entries) {
        const label = labels.find(item => item.el === entry.target);
        if (label && !label.el.hidden) {
          label.width = entry.borderBoxSize?.[0]?.inlineSize ?? entry.target.offsetWidth;
          label.height = entry.borderBoxSize?.[0]?.blockSize ?? entry.target.offsetHeight;
        }
      }
      request();
    });
    labels.forEach(label => labelObserver.observe(label.el));

    function resize(animate = false) {
      const w = canvas.clientWidth, h = canvas.clientHeight;
      const changed = width !== w || height !== h;
      width = w;
      height = h;
      // Keep the background canvas under five megapixels on high-DPI monitors.
      dpr = Math.min(devicePixelRatio || 1, 1.6, Math.sqrt(5000000 / Math.max(1, w * h)));
      const pixelWidth = Math.round(w * dpr), pixelHeight = Math.round(h * dpr);
      if (canvas.width !== pixelWidth) canvas.width = pixelWidth;
      if (canvas.height !== pixelHeight) canvas.height = pixelHeight;
      if (w < 2 || h < 2) return;
      if (changed || !viewport) viewport = viewportFrame(w, h);
      if (changed || animate || !view) {
        const smooth = animate || Boolean(viewTransition) || focusTarget >= 0;
        const fullView = focusTarget < 0 ? viewport : viewportFrame(workspace?.clientWidth ?? w, h);
        const to = {
          ...viewport,
          point: vertices[focusTarget] ?? origin,
          scale: focusTarget < 0 ? viewport.scale : Math.max(viewport.scale * 1.90, fullView.scale * 1.24)
        };
        // The panel can resize the canvas immediately. Start from the actual
        // on-screen center and scale, so the resize and the push-in share one motion.
        if (smooth && view && !reducedMotion) viewTransition = { from: view, to, start: clock };
        else {
          view = to;
          viewTransition = null;
          if (changed) {
            for (const label of labels) {
              label.anchor = undefined;
              label.pending = label.transition = null;
            }
          }
        }
      }
      request();
    }
    new ResizeObserver(() => resize()).observe(canvas);

    function focusPlanet(index) {
      if (index === focusTarget) return;
      focusTarget = index;
      resize(true);
    }

    function quad(path, a, b, c, d) {
      path.moveTo(a.x, a.y);
      path.lineTo(b.x, b.y);
      path.lineTo(c.x, c.y);
      path.lineTo(d.x, d.y);
      path.closePath();
    }

    function segment(path, a, b) {
      path.moveTo(a.x, a.y);
      path.lineTo(b.x, b.y);
    }

    function orbitSegments(project) {
      const time = surfaceClock / 1000;
      const latestFlow = activeFlows.length ? activeFlows[activeFlows.length - 1] : null;
      const transmitting = Boolean(latestFlow);
      // 双旋角速度：内环顺时针极缓自转，外环逆时针极缓自转（Oblivion / Territory FUI 机械双旋感）
      const innerShift = reducedMotion ? 0 : (time * 0.009) % 1;
      const outerShift = reducedMotion ? 0 : (-time * 0.0065) % 1;
      const ripplePhase = transmitting && !reducedMotion ? ((clock - latestFlow.start) % 1400) / 1400 : (transmitting ? .45 : -1);
      const rippleRadius = ripplePhase >= 0 ? ringOuterRadius + ripplePhase * .22 : 0;

      // The slow waveform is independent of the camera. Reproject it every frame.
      if (time - waveTime >= 1 / 30 || transmitting !== waveActive) {
        waveTime = time;
        waveActive = transmitting;
        signals = Array.from({ length: ringSlices }, (_, i) => sampleSectorWave(i / ringSlices, time, transmitting));
      }
      const projected = ringMesh.map((slice, index) => {
        const sig = signals[index % ringSlices];
        const u = index / ringSlices;
        const innerHudState = inArcIntervals(u - innerShift, innerArcs);
        const outerHudState = inArcIntervals(u - outerShift, outerArcs);
        return {
          inner: project(slice.inner),
          outer: project(slice.outer),
          bevel: project(slice.bevel),
          tickIn: slice.tickIn ? project(slice.tickIn) : null,
          isCardinal: slice.isCardinal,
          isMajorTick: slice.isMajorTick,
          astrolabe: project(slice.astrolabe),
          astrolabeCap: project(slice.astrolabeCap),
          outerHud: project(slice.outerHud),
          outerHudCap: project(slice.outerHudCap),
          innerHudState,
          outerHudState,
          waveA: sig.envelope > .02 ? project(ringPoint(slice.angle, ringOuterRadius + sig.waveA)) : null,
          waveB: sig.envelope > .04 ? project(ringPoint(slice.angle, ringOuterRadius + sig.waveB)) : null,
          ripplePt: ripplePhase >= 0 ? project(ringPoint(slice.angle, rippleRadius + sig.waveB * .45)) : null,
          ripplePhase,
          signal: sig
        };
      });
      return projected.slice(0, -1).map((a, index) => {
        const b = projected[index + 1];
        return { depth: (a.outer.depth + b.outer.depth) / 2, a, b };
      });
    }

    function drawRingSegments(segments) {
      if (!segments.length) return;
      const bands = [];
      const minorTicks = new Path2D();
      const majorTicks = new Path2D();
      const innerBaseArc = new Path2D();
      const innerActiveArc = new Path2D();
      const innerCaps = new Path2D();
      const outerBaseArc = new Path2D();
      const outerActiveArc = new Path2D();
      const outerCaps = new Path2D();
      const waveFillA = new Path2D();
      const waveLineA = new Path2D();
      const waveLineB = new Path2D();
      const activeRipple = new Path2D();
      const traces = new Path2D();
      const cardinalMarks = [];
      const waveCrests = [];
      let ripplePhase = -1;

      for (const { a, b, depth } of segments) {
        const front = clamp((1.65 - depth) / 3.3, 0, 1);
        const shade = Math.round(front * (ringShades.length - 1));
        const paths = bands[shade] ??= {
          face: new Path2D(), side: new Path2D(), inner: new Path2D(), outer: new Path2D(), edge: new Path2D()
        };
        quad(paths.face, a.inner, a.outer, b.outer, b.inner);
        quad(paths.side, a.outer, a.bevel, b.bevel, b.outer);
        segment(paths.inner, a.inner, b.inner);
        segment(paths.outer, a.outer, b.outer);
        segment(paths.edge, a.bevel, b.bevel);

        // 主星仪精密刻度
        if (a.tickIn) {
          segment(a.isMajorTick ? majorTicks : minorTicks, a.tickIn, a.inner);
        }
        if (a.isCardinal) cardinalMarks.push({ p: a.tickIn ?? a.inner, front });

        // 内侧顺时针缓转精密断弧环 + 端帽
        segment(innerBaseArc, a.astrolabe, b.astrolabe);
        if (a.innerHudState.inside && b.innerHudState.inside) {
          segment(innerActiveArc, a.astrolabe, b.astrolabe);
        }
        if (a.innerHudState.atStart || a.innerHudState.atEnd) {
          segment(innerCaps, a.astrolabe, a.astrolabeCap);
        }

        // 外侧逆时针缓转遥测断弧环 + 端帽
        segment(outerBaseArc, a.outerHud, b.outerHud);
        if (a.outerHudState.inside && b.outerHudState.inside) {
          segment(outerActiveArc, a.outerHud, b.outerHud);
        }
        if (a.outerHudState.atStart || a.outerHudState.atEnd) {
          segment(outerCaps, a.outerHud, a.outerHudCap);
        }

        // 仅在局部高能扇区浮现平滑波形涟漪（无硬直梳齿）
        if (a.waveA && b.waveA) {
          quad(waveFillA, a.outer, a.waveA, b.waveA, b.outer);
          segment(waveLineA, a.waveA, b.waveA);
          if (a.signal.sheen > .62) waveCrests.push({ p: a.waveA, front, sheen: a.signal.sheen });
        }
        if (a.waveB && b.waveB) {
          segment(waveLineB, a.waveB, b.waveB);
        }
        if (a.signal.sheen > .42) {
          segment(traces, a.outer, b.outer);
        }
        if (a.ripplePt && b.ripplePt) {
          ripplePhase = a.ripplePhase;
          segment(activeRipple, a.ripplePt, b.ripplePt);
        }
      }

      // 1. 内外极淡辅助底轨（营造双旋仪表纵深）
      ctx.lineWidth = .62;
      ctx.strokeStyle = 'rgba(148, 170, 226, 0.10)';
      ctx.stroke(innerBaseArc);
      ctx.setLineDash([2, 7]);
      ctx.strokeStyle = 'rgba(138, 178, 228, 0.11)';
      ctx.stroke(outerBaseArc);
      ctx.setLineDash([]);

      // 2. 主星仪主体与斜面高光
      for (const [shade, paths] of bands.entries()) {
        if (!paths) continue;
        const tones = ringShades[shade];
        ctx.fillStyle = tones.face;
        ctx.fill(paths.face);
        ctx.fillStyle = tones.side;
        ctx.fill(paths.side);
        ctx.lineWidth = .85;
        ctx.strokeStyle = tones.inner;
        ctx.stroke(paths.inner);
        ctx.lineWidth = 1.05;
        ctx.strokeStyle = tones.outer;
        ctx.stroke(paths.outer);
        if (tones.edge) {
          ctx.lineWidth = .76;
          ctx.strokeStyle = tones.edge;
          ctx.stroke(paths.edge);
        }
      }

      // 3. 精密经纬刻度与四象限菱形准星
      ctx.lineWidth = .68;
      ctx.strokeStyle = 'rgba(156, 176, 232, 0.22)';
      ctx.stroke(minorTicks);
      ctx.lineWidth = 1.02;
      ctx.strokeStyle = 'rgba(182, 214, 252, 0.48)';
      ctx.stroke(majorTicks);
      for (const { p, front } of cardinalMarks) {
        const s = 2.8 + front * 1.1;
        ctx.fillStyle = `rgba(210, 234, 255, ${(.38 + front * .48).toFixed(2)})`;
        ctx.beginPath();
        ctx.moveTo(p.x, p.y - s);
        ctx.lineTo(p.x + s * .70, p.y);
        ctx.lineTo(p.x, p.y + s);
        ctx.lineTo(p.x - s * .70, p.y);
        ctx.closePath();
        ctx.fill();
      }

      // 4. 双旋 FUI 精密断弧与端帽（内环冷星紫、外环冰青银）
      ctx.lineWidth = 1.25;
      ctx.strokeStyle = 'rgba(188, 172, 255, 0.42)';
      ctx.stroke(innerActiveArc);
      ctx.lineWidth = 1.1;
      ctx.strokeStyle = 'rgba(208, 198, 255, 0.62)';
      ctx.stroke(innerCaps);

      ctx.lineWidth = 1.15;
      ctx.strokeStyle = 'rgba(128, 214, 246, 0.36)';
      ctx.stroke(outerActiveArc);
      ctx.lineWidth = 1.05;
      ctx.strokeStyle = 'rgba(166, 232, 255, 0.56)';
      ctx.stroke(outerCaps);

      // 5. 局部高能扇区的丝滑波形涟漪（柔光面 + 双波丝 + 稀疏微星峰点）
      ctx.fillStyle = 'rgba(130, 178, 255, 0.11)';
      ctx.fill(waveFillA);
      ctx.lineWidth = 3.2;
      ctx.strokeStyle = 'rgba(116, 216, 255, 0.16)';
      ctx.stroke(waveLineA);
      ctx.lineWidth = 1.18;
      ctx.strokeStyle = 'rgba(196, 240, 255, 0.86)';
      ctx.stroke(waveLineA);
      ctx.lineWidth = .92;
      ctx.strokeStyle = 'rgba(176, 158, 255, 0.58)';
      ctx.stroke(waveLineB);
      ctx.lineWidth = 1.32;
      ctx.strokeStyle = 'rgba(164, 236, 252, 0.68)';
      ctx.stroke(traces);

      for (const { p, front, sheen } of waveCrests) {
        const r = .85 + front * .45;
        point(ctx, p.x, p.y, r * 2.4, `rgba(148, 230, 255, ${(sheen * .22).toFixed(2)})`);
        point(ctx, p.x, p.y, r, `rgba(236, 250, 255, ${(sheen * .85).toFixed(2)})`);
      }

      // 6. 派单/回执触发时的星环共振扩散涟漪
      if (ripplePhase >= 0) {
        const latestFlow = activeFlows.length ? activeFlows[activeFlows.length - 1] : null;
        const fade = (1 - ripplePhase) * (1 - ripplePhase);
        const rippleColor = latestFlow ? colors[latestFlow.to] : '#9ceeff';
        const hexGlow = Math.round(fade * 70).toString(16).padStart(2, '0');
        const hexCore = Math.round(fade * 190).toString(16).padStart(2, '0');
        ctx.lineWidth = 3.6;
        ctx.strokeStyle = rippleColor + hexGlow;
        ctx.stroke(activeRipple);
        ctx.lineWidth = 1.15;
        ctx.strokeStyle = rippleColor + hexCore;
        ctx.stroke(activeRipple);
      }
    }

    function drawLink(from, to) {
      const a = points[from], b = points[to];
      const length = Math.hypot(b.x - a.x, b.y - a.y);
      if (length < a.r + b.r + 12) return;
      const x = (b.x - a.x) / length, y = (b.y - a.y) / length;
      const start = { x: a.x + x * a.r, y: a.y + y * a.r };
      const end = { x: b.x - x * b.r, y: b.y - y * b.r };
      const position = (u, offset = 0) => ({
        x: start.x + (end.x - start.x) * u - y * offset,
        y: start.y + (end.y - start.y) * u + x * offset
      });
      // 静态渐变星丝：两端呼应对应星球主题色，中段柔和通透
      const baseGrad = ctx.createLinearGradient(start.x, start.y, end.x, end.y);
      baseGrad.addColorStop(0, colors[from] + '70');
      baseGrad.addColorStop(.5, '#86a6d83d');
      baseGrad.addColorStop(1, colors[to] + '70');
      line(ctx, start, end, baseGrad, 1.05);
      ctx.setLineDash([2, 8, 1, 6]);
      line(ctx, position(0, 3), position(1, 3), '#758ed632', .72);
      ctx.setLineDash([]);
      for (const u of [.28, .72]) {
        const m = position(u);
        point(ctx, m.x, m.y, 1.35, (u < .5 ? colors[from] : colors[to]) + 'b5');
      }
      const matchingFlows = activeFlows.filter(f => f.from === from && f.to === to);
      if (!matchingFlows.length) return;
      for (const flow of matchingFlows) {
        const phase = reducedMotion ? .62 : ((clock - flow.start + 90) % 1160) / 1160;
        const gradient = ctx.createLinearGradient(start.x, start.y, end.x, end.y);
        gradient.addColorStop(0, colors[from] + 'd8');
        gradient.addColorStop(.5, '#82f8ff');
        gradient.addColorStop(1, colors[to]);
        line(ctx, start, end, '#46ecff2e', 9.5);
        line(ctx, start, end, '#88f4ff52', 3.4);
        line(ctx, start, end, gradient, 1.65);
        ctx.setLineDash([6, 5, 1.5, 5]);
        ctx.lineDashOffset = reducedMotion ? 0 : -(clock - flow.start) / 21;
        line(ctx, position(0, -5), position(1, -5), '#66e4ffc4', .95);
        line(ctx, position(0, 5), position(1, 5), '#b7a0ffd4', .9);
        ctx.setLineDash([]);
        ctx.lineDashOffset = 0;

        // 流线型彗星光矛 + 柔光尾迹 + 跟随星尘
        const tail = position(Math.max(0, phase - .28));
        const p = position(phase);
        const trail = ctx.createLinearGradient(tail.x, tail.y, p.x, p.y);
        trail.addColorStop(0, '#5cebff00');
        trail.addColorStop(.65, colors[from] + 'aa');
        trail.addColorStop(1, '#f4ffff');
        line(ctx, tail, p, trail, 3.6);
        ctx.drawImage(halos[from], p.x - 24, p.y - 24, 48, 48);

        ctx.save();
        ctx.translate(p.x, p.y);
        ctx.rotate(Math.atan2(y, x));
        ctx.fillStyle = '#f2ffff';
        ctx.beginPath();
        ctx.moveTo(9, 0);
        ctx.quadraticCurveTo(1, 2.8, -11, 0);
        ctx.quadraticCurveTo(1, -2.8, 9, 0);
        ctx.closePath();
        ctx.fill();
        ctx.fillStyle = '#7bf0ff';
        point(ctx, -14, -2.6, 1.4, '#7bf0ff');
        point(ctx, -20, 2.2, 1.15, colors[to]);
        point(ctx, -27, -0.8, .9, '#c8f8ff');
        ctx.restore();

        // 抵达目标星球时的双圈共振涟漪
        if (phase > .72) {
          const wave = (phase - .72) / .28;
          const alpha1 = Math.round((1 - wave) * 185).toString(16).padStart(2, '0');
          const alpha2 = Math.round((1 - wave) * 95).toString(16).padStart(2, '0');
          ellipse(ctx, b.x, b.y, b.r + 4 + wave * 16, b.r + 4 + wave * 16, 0, colors[to] + alpha1, 1.35);
          ellipse(ctx, b.x, b.y, b.r + 10 + wave * 24, b.r + 10 + wave * 24, 0, '#96f4ff' + alpha2, .85);
        }
      }
    }

    // 哈基米 (0)：星球顶部全息紫粉猫耳朵（含全息扫描纹与偶发轻盈抖耳）
    function drawHoloCatEars(p) {
      const { x, y, r } = p;
      const hot = selected === 0 || hovered === 0;
      const pulse = reducedMotion ? 0.5 : (0.5 + 0.5 * Math.sin(surfaceClock * 0.0032));
      // 每 ~4.6 秒右耳轻抖一次，增加生命感
      const twitchCycle = reducedMotion ? 0 : (surfaceClock % 4600);
      const twitch = twitchCycle < 360 ? Math.sin((twitchCycle / 360) * Math.PI * 2) * 0.095 : 0;

      for (const side of [-1, 1]) {
        ctx.save();
        ctx.translate(x, y);
        const baseAngle = side * 0.52 + (side === 1 ? twitch : 0);
        ctx.rotate(baseAngle);

        const baseY = -r * 0.88;
        const tipY = -r * (hot ? 1.62 : 1.56);
        const halfW = r * 0.34;
        const tipShift = side * r * 0.08;

        // 外耳全息渐变填充
        const fillGrad = ctx.createLinearGradient(0, baseY, tipShift, tipY);
        fillGrad.addColorStop(0, `rgba(183, 148, 255, ${hot ? 0.34 : 0.22})`);
        fillGrad.addColorStop(0.65, `rgba(232, 176, 255, ${hot ? 0.26 : 0.14})`);
        fillGrad.addColorStop(1, `rgba(255, 224, 255, ${hot ? 0.42 : 0.26})`);

        ctx.beginPath();
        ctx.moveTo(-halfW, baseY);
        ctx.quadraticCurveTo(-halfW * 0.52, baseY - r * 0.38, tipShift, tipY);
        ctx.quadraticCurveTo(halfW * 0.52, baseY - r * 0.38, halfW, baseY);
        ctx.quadraticCurveTo(0, baseY - r * 0.08, -halfW, baseY);
        ctx.closePath();
        ctx.fillStyle = fillGrad;
        ctx.fill();

        // 外耳全息霓虹辉光描边
        ctx.strokeStyle = `rgba(183, 148, 255, ${0.32 + pulse * 0.18 + (hot ? 0.22 : 0)})`;
        ctx.lineWidth = 3.4;
        ctx.stroke();
        ctx.strokeStyle = hot ? '#f4e6ff' : '#d8beff';
        ctx.lineWidth = 1.35;
        ctx.stroke();

        // 内耳全息柔粉三角
        const inBaseY = baseY - r * 0.06;
        const inTipY = tipY + r * 0.22;
        const inHalfW = halfW * 0.56;
        ctx.beginPath();
        ctx.moveTo(-inHalfW, inBaseY);
        ctx.quadraticCurveTo(-inHalfW * 0.42, inBaseY - r * 0.24, tipShift * 0.72, inTipY);
        ctx.quadraticCurveTo(inHalfW * 0.42, inBaseY - r * 0.24, inHalfW, inBaseY);
        ctx.closePath();
        ctx.fillStyle = `rgba(255, 172, 232, ${hot ? 0.34 : 0.20})`;
        ctx.fill();
        ctx.strokeStyle = `rgba(255, 198, 244, ${hot ? 0.85 : 0.56})`;
        ctx.lineWidth = 0.95;
        ctx.stroke();

        // 精细水平全息扫描线
        ctx.strokeStyle = `rgba(220, 206, 255, ${0.24 + pulse * 0.14})`;
        ctx.lineWidth = 0.75;
        for (const frac of [0.28, 0.52, 0.74]) {
          const sy = baseY + (tipY - baseY) * frac;
          const sw = halfW * (1 - frac * 0.82);
          ctx.beginPath();
          ctx.moveTo(tipShift * frac - sw, sy);
          ctx.lineTo(tipShift * frac + sw, sy);
          ctx.stroke();
        }

        // 耳尖星芒光点
        point(ctx, tipShift, tipY, hot ? 3.4 : 2.5, 'rgba(244, 198, 255, 0.42)');
        point(ctx, tipShift, tipY, hot ? 1.65 : 1.25, '#fff4ff');
        ctx.restore();
      }
    }

    // 大小姐 (3)：星球上方全息悬浮小王冠（暖金线框 + 三颗星钻光点 + 磁浮微呼吸）
    function drawHoloCrown(p) {
      const { x, y, r } = p;
      const hot = selected === 3 || hovered === 3;
      const pulse = reducedMotion ? 0.5 : (0.5 + 0.5 * Math.sin(surfaceClock * 0.0026 + 1.1));
      const floatY = reducedMotion ? 0 : Math.sin(surfaceClock * 0.0022) * 2.1;

      ctx.save();
      ctx.translate(x, y);
      ctx.rotate(0.08);

      const baseY = -r * 1.15 - floatY - (hot ? 1.8 : 0);
      const halfW = r * 0.52;
      const midPeakY = baseY - r * 0.56;
      const sidePeakY = baseY - r * 0.41;
      const valleyY = baseY - r * 0.21;

      // 底部悬浮投影微光弧
      ctx.beginPath();
      ctx.ellipse(0, baseY + r * 0.05, halfW * 0.88, r * 0.10, 0, 0, tau);
      ctx.strokeStyle = `rgba(255, 192, 122, ${0.26 + pulse * 0.18})`;
      ctx.lineWidth = 1.0;
      ctx.stroke();

      // 三尖王冠轮廓与全息填充
      const fillGrad = ctx.createLinearGradient(0, baseY, 0, midPeakY);
      fillGrad.addColorStop(0, `rgba(255, 160, 104, ${hot ? 0.34 : 0.22})`);
      fillGrad.addColorStop(0.6, `rgba(255, 206, 136, ${hot ? 0.26 : 0.14})`);
      fillGrad.addColorStop(1, `rgba(255, 240, 196, ${hot ? 0.44 : 0.28})`);

      ctx.beginPath();
      ctx.moveTo(-halfW * 0.86, baseY);
      ctx.lineTo(-halfW, sidePeakY);
      ctx.lineTo(-halfW * 0.40, valleyY);
      ctx.lineTo(0, midPeakY);
      ctx.lineTo(halfW * 0.40, valleyY);
      ctx.lineTo(halfW, sidePeakY);
      ctx.lineTo(halfW * 0.86, baseY);
      ctx.quadraticCurveTo(0, baseY + r * 0.11, -halfW * 0.86, baseY);
      ctx.closePath();
      ctx.fillStyle = fillGrad;
      ctx.fill();

      // 外发光 + 暖金全息线框
      ctx.strokeStyle = `rgba(255, 168, 104, ${0.34 + pulse * 0.20 + (hot ? 0.22 : 0)})`;
      ctx.lineWidth = 3.2;
      ctx.stroke();
      ctx.strokeStyle = hot ? '#fff1cf' : '#ffc88c';
      ctx.lineWidth = 1.3;
      ctx.stroke();

      // 冠身内弧装饰与全息横纹
      ctx.beginPath();
      ctx.moveTo(-halfW * 0.78, baseY - r * 0.08);
      ctx.quadraticCurveTo(0, baseY + r * 0.02, halfW * 0.78, baseY - r * 0.08);
      ctx.strokeStyle = `rgba(255, 232, 184, ${hot ? 0.80 : 0.54})`;
      ctx.lineWidth = 0.9;
      ctx.stroke();

      // 中央菱形徽记
      const gemY = baseY - r * 0.16;
      const gemR = Math.max(2.0, r * 0.075);
      ctx.beginPath();
      ctx.moveTo(0, gemY - gemR * 1.25);
      ctx.lineTo(gemR * 0.85, gemY);
      ctx.lineTo(0, gemY + gemR * 1.25);
      ctx.lineTo(-gemR * 0.85, gemY);
      ctx.closePath();
      ctx.fillStyle = '#ffecc4';
      ctx.fill();

      // 三颗冠尖星钻光点（中尖带微十字星芒）
      const peaks = [
        { px: -halfW, py: sidePeakY, pr: hot ? 1.8 : 1.4, main: false },
        { px: 0, py: midPeakY, pr: hot ? 2.4 : 1.9, main: true },
        { px: halfW, py: sidePeakY, pr: hot ? 1.8 : 1.4, main: false }
      ];
      for (const pk of peaks) {
        point(ctx, pk.px, pk.py, pk.pr * 2.4, `rgba(255, 204, 134, ${0.36 + pulse * 0.22})`);
        point(ctx, pk.px, pk.py, pk.pr, '#fff8e6');
        if (pk.main) {
          const arm = pk.pr * (2.6 + pulse * 1.0);
          ctx.strokeStyle = `rgba(255, 244, 214, ${0.58 + pulse * 0.30})`;
          ctx.lineWidth = 0.85;
          ctx.beginPath();
          ctx.moveTo(pk.px - arm, pk.py);
          ctx.lineTo(pk.px + arm, pk.py);
          ctx.moveTo(pk.px, pk.py - arm);
          ctx.lineTo(pk.px, pk.py + arm);
          ctx.stroke();
        }
      }
      ctx.restore();
    }

    // 大白龙 (1)：计算绕轨小卫星 Dot 的屏幕坐标与可点击态
    function computeCodexDot(p) {
      const { x, y, r } = p;
      const tilt = 0.24;
      const rx = r * 1.72;
      const ry = rx * 0.36;
      const ox = Math.cos(dotAngle) * rx;
      const oy = Math.sin(dotAngle) * ry;
      const ct = Math.cos(tilt), st = Math.sin(tilt);
      const sx = x + ox * ct - oy * st;
      const sy = y + ox * st + oy * ct;
      const front = Math.sin(dotAngle) >= 0;
      const dotR = clamp(r * 0.245, 6.2, 11.2);
      const occluded = !front && Math.hypot(sx - x, sy - y) < r * 0.86;
      return { x: sx, y: sy, r: dotR, front, clickable: !occluded, planetX: x, planetY: y, planetR: r };
    }

    function drawCodexDot(state) {
      const { x, y, r } = state;
      const pulse = reducedMotion ? 0.5 : (0.5 + 0.5 * Math.sin(surfaceClock * 0.0042));
      const hot = dotHovered;

      ctx.save();
      // 柔和呼吸外光晕（OpenAI Dot 晶莹灵动感）
      const haloR = r * (hot ? 2.85 : 2.25 + pulse * 0.24);
      const halo = ctx.createRadialGradient(x, y, r * 0.2, x, y, haloR);
      halo.addColorStop(0, hot ? 'rgba(186, 238, 255, 0.72)' : 'rgba(165, 224, 255, 0.44)');
      halo.addColorStop(0.45, hot ? 'rgba(125, 190, 255, 0.34)' : 'rgba(129, 140, 248, 0.18)');
      halo.addColorStop(1, 'rgba(99, 102, 241, 0)');
      ctx.fillStyle = halo;
      ctx.beginPath();
      ctx.arc(x, y, haloR, 0, tau);
      ctx.fill();

      // 小卫星球体渐变
      const body = ctx.createRadialGradient(x - r * 0.32, y - r * 0.34, r * 0.12, x, y, r);
      body.addColorStop(0, '#ffffff');
      body.addColorStop(0.38, '#dff6ff');
      body.addColorStop(0.76, '#7dd3fc');
      body.addColorStop(1, '#4f6ef7');
      ctx.fillStyle = body;
      ctx.beginPath();
      ctx.arc(x, y, r, 0, tau);
      ctx.fill();

      // 精细边缘亮圈
      ctx.strokeStyle = hot ? '#ffffff' : 'rgba(230, 247, 255, 0.86)';
      ctx.lineWidth = hot ? 1.45 : 1.0;
      ctx.stroke();

      // 悬停态：外圈全息锁定虚线环
      if (hot) {
        ctx.setLineDash([3, 3]);
        ctx.beginPath();
        ctx.arc(x, y, r + 5.5, 0, tau);
        ctx.strokeStyle = 'rgba(186, 238, 255, 0.88)';
        ctx.lineWidth = 1.1;
        ctx.stroke();
        ctx.setLineDash([]);
      }
      ctx.restore();
    }

    function drawCodexDotLabel() {
      if (!dotState || !dotState.clickable) return;
      const { x, y, r } = dotState;
      ctx.save();
      if (dotHovered) {
        const text = 'Dot · 点击对话';
        ctx.font = '600 11px "Segoe UI Variable Text", "Microsoft YaHei UI", sans-serif';
        const tw = ctx.measureText(text).width;
        const padX = 9, boxH = 22, boxW = tw + padX * 2 + 10;
        const bx = clamp(x - boxW / 2, 8, width - boxW - 8);
        const by = Math.max(8, y - r - boxH - 9);
        ctx.fillStyle = 'rgba(11, 18, 36, 0.92)';
        ctx.strokeStyle = 'rgba(147, 218, 255, 0.68)';
        ctx.lineWidth = 1;
        ctx.beginPath();
        ctx.roundRect(bx, by, boxW, boxH, 999);
        ctx.fill();
        ctx.stroke();
        point(ctx, bx + 11, by + boxH / 2, 3.1, '#7dd3fc');
        ctx.fillStyle = '#eef8ff';
        ctx.textAlign = 'left';
        ctx.textBaseline = 'middle';
        ctx.fillText(text, bx + 18, by + boxH / 2 + 0.5);
      } else {
        // 沿大白龙中心向外的径向深空侧摆放 Dot 标签，避免贴到星球亮面或挤到名牌
        const dx = x - dotState.planetX;
        const dy = y - dotState.planetY;
        const len = Math.hypot(dx, dy) || 1;
        const ux = dx / len;
        const uy = dy / len;
        const lx = x + ux * (r + 12);
        const ly = y + uy * (r + 11);
        ctx.font = '600 10.5px "Segoe UI Variable Text", "Segoe UI", sans-serif';
        ctx.textAlign = 'center';
        ctx.textBaseline = 'middle';
        ctx.lineWidth = 3;
        ctx.lineJoin = 'round';
        ctx.strokeStyle = 'rgba(4, 8, 18, 0.88)';
        ctx.strokeText('Dot', lx, ly);
        ctx.fillStyle = 'rgba(222, 244, 255, 0.92)';
        ctx.fillText('Dot', lx, ly);
      }
      ctx.restore();
    }

    function planetRing(p, front) {
      const { x, y, r, index } = p;
      // 大肥鱼 (2)：保留专属冰蓝尘埃星环不变
      if (index === 2) {
        const radius = r * 2.16;
        ctx.save();
        ctx.translate(x, y);
        ctx.rotate(-.33 + .11 * camera.right[2]);
        ctx.scale(1, .91 + .09 * Math.abs(camera.depth[2]));
        ctx.drawImage(dustRing[Number(front)], -radius, -radius, radius * 2, radius * 2);
        ctx.restore();
        return;
      }
      // 大白龙 (1)：专属小卫星 Dot 轨道 + 按前后半圈自然遮挡绘制 Dot
      if (index === 1) {
        const start = front ? 0 : Math.PI;
        const end = start + Math.PI;
        const tilt = 0.24;
        const rx = r * 1.72, ry = rx * 0.36;
        ctx.save();
        ctx.setLineDash(front ? [10, 5, 2, 5] : [6, 6]);
        ctx.beginPath();
        ctx.ellipse(x, y, rx, ry, tilt, start, end);
        ctx.strokeStyle = front
          ? (dotHovered ? 'rgba(165, 228, 255, 0.78)' : 'rgba(220, 236, 255, 0.52)')
          : 'rgba(200, 220, 255, 0.22)';
        ctx.lineWidth = dotHovered ? 1.25 : 0.95;
        ctx.stroke();
        ctx.setLineDash([]);
        ctx.restore();
        if (dotState && dotState.front === front) drawCodexDot(dotState);
        return;
      }
      // 哈基米 (0) 与 大小姐 (3)：仅保留极克制微光基环，突出各自全息猫耳与全息王冠挂件
      const start = front ? 0 : Math.PI;
      const end = start + Math.PI;
      const tilt = index === 0 ? -.38 : -.32;
      const squash = 0.34;
      ctx.beginPath();
      ctx.ellipse(x, y, r * 1.28, r * 1.28 * squash, tilt, start, end);
      ctx.strokeStyle = colors[index] + (front ? '46' : '1f');
      ctx.lineWidth = 0.85;
      ctx.stroke();
    }

    function drawPlanet(p) {
      const { x, y, r, index } = p, color = colors[index];
      if (index === 1) dotState = computeCodexDot(p);
      planetRing(p, false);
      const margin = r * 1.016;
      const image = textures[index](surfaceClock);
      ctx.drawImage(image, x - margin, y - margin, margin * 2, margin * 2);
      // 柔和大气边缘微光
      ellipse(ctx, x, y, r + .6, r + .6, 0, color + '8c', .95);
      planetRing(p, true);
      if (index === 0) drawHoloCatEars(p);
      else if (index === 3) drawHoloCrown(p);
      if (selected === index) {
        // 选中态：精密 4 段仪盘锁定准星弧
        const rot = reducedMotion ? 0 : surfaceClock * 0.00028;
        const lockR = r + 9.5;
        ctx.strokeStyle = color + 'cc';
        ctx.lineWidth = 1.25;
        for (let q = 0; q < 4; q++) {
          const a0 = rot + q * (Math.PI / 2) + .22;
          const a1 = rot + (q + 1) * (Math.PI / 2) - .22;
          ctx.beginPath();
          ctx.arc(x, y, lockR, a0, a1);
          ctx.stroke();
          const mid = (a0 + a1) * .5;
          line(ctx,
            { x: x + Math.cos(mid) * (lockR - 2.5), y: y + Math.sin(mid) * (lockR - 2.5) },
            { x: x + Math.cos(mid) * (lockR + 2.5), y: y + Math.sin(mid) * (lockR + 2.5) },
            color + '9e', 1);
        }
      } else if (hovered === index) {
        // 悬停态：柔和双层光环提示可点击聚焦
        ellipse(ctx, x, y, r + 5.5, r + 5.5, 0, color + 'a8', 1.35);
        ctx.setLineDash([4, 5]);
        ellipse(ctx, x, y, r + 10.5, r + 10.5, 0, color + '66', .95);
        ctx.setLineDash([]);
      } else if (index === 0 || activeFlows.some(f => f.from === index && f.to === index)) {
        ctx.setLineDash([2, 6]);
        ellipse(ctx, x, y, r + 8.5, r + 8.5, 0, color + '72', 1.0);
        ctx.setLineDash([]);
      }
    }

    function spawnShootingStar() {
      const fromRight = Math.random() > 0.35;
      const startX = fromRight ? width * (0.48 + Math.random() * 0.48) : width * (0.04 + Math.random() * 0.48);
      const startY = height * (0.04 + Math.random() * 0.36);
      const angle = fromRight ? (2.42 + Math.random() * 0.32) : (0.42 + Math.random() * 0.32);
      const speed = 340 + Math.random() * 240;
      shootingStars.push({
        startX, startY,
        vx: Math.cos(angle) * speed,
        vy: Math.sin(angle) * speed,
        length: 78 + Math.random() * 76,
        born: clock,
        life: 760 + Math.random() * 480,
        hue: Math.random() > 0.45 ? '186, 226, 255' : '216, 198, 255'
      });
    }

    function projectStars(t) {
      if (t - starTime < .05 && starCamera === camera.right && width === starWidth && height === starHeight) return;
      starTime = t;
      starCamera = camera.right;
      starWidth = width;
      starHeight = height;
      visibleCount = 0;
      const { right, up, depth } = camera;
      const radius = Math.hypot(width, height) * .64;
      const cx = width * .5, cy = height * .5;
      // 天球绕极轴极缓自转（约 12 分钟一圈），减弱动效时静止
      const spin = reducedMotion ? 0 : t * .0087, sc = Math.cos(spin), ss = Math.sin(spin);
      for (const star of starfield) {
        const dx = star.dir[0] * sc - star.dir[1] * ss, dy = star.dir[0] * ss + star.dir[1] * sc, dz = star.dir[2];
        const z = dx * depth[0] + dy * depth[1] + dz * depth[2];
        if (z < -0.15) continue;
        const sx = cx + (dx * right[0] + dy * right[1] + dz * right[2]) * radius;
        const sy = cy - (dx * up[0] + dy * up[1] + dz * up[2]) * radius;
        if (sx < -8 || sx > width + 8 || sy < -8 || sy > height + 8) continue;
        const slot = visibleStars[visibleCount] ??= {};
        slot.star = star; slot.sx = sx; slot.sy = sy; slot.z = z;
        visibleCount++;
      }
    }

    function drawAmbientSpace(centerPoint) {
      const t = surfaceClock / 1000;
      projectStars(t);
      for (let i = 0; i < visibleCount; i++) {
        const { star, sx, sy, z } = visibleStars[i];
        const twinkle = reducedMotion ? 1 : (.64 + .36 * Math.sin(t * star.speed + star.phase));
        const a = star.alpha * twinkle * clamp((z + .15) * 1.15, 0, 1);
        ctx.globalAlpha = a;
        point(ctx, sx, sy, star.size, star.color);
        if (star.tier === 2 && a > 0.25) {
          const flare = star.size * 3.1 * twinkle;
          ctx.globalAlpha = a * 0.26;
          point(ctx, sx, sy, star.size * 2.5, star.color);
          ctx.globalAlpha = a * 0.48;
          ctx.strokeStyle = star.color;
          ctx.lineWidth = 0.7;
          ctx.beginPath();
          ctx.moveTo(sx - flare, sy);
          ctx.lineTo(sx + flare, sy);
          ctx.moveTo(sx, sy - flare);
          ctx.lineTo(sx, sy + flare);
          ctx.stroke();
        }
      }
      ctx.globalAlpha = 1;

      // 真实星座连线与亮星中文名彩蛋（按 C 键或顶栏开关切换，默认关闭以保持纯净黑空）
      if (constellationsEnabled && constellationData.length) {
        const { right, up, depth } = camera;
        const radius = Math.hypot(width, height) * .64;
        const cx = width * .5, cy = height * .5;
        const spin = reducedMotion ? 0 : t * .0087, sc = Math.cos(spin), ss = Math.sin(spin);
        const projectDir = dir => {
          const dx = dir[0] * sc - dir[1] * ss, dy = dir[0] * ss + dir[1] * sc, dz = dir[2];
          const z = dx * depth[0] + dy * depth[1] + dz * depth[2];
          if (z < 0.02) return null;
          return {
            x: cx + (dx * right[0] + dy * right[1] + dz * right[2]) * radius,
            y: cy - (dx * up[0] + dy * up[1] + dz * up[2]) * radius,
            z
          };
        };
        ctx.save();
        ctx.strokeStyle = 'rgba(136, 194, 255, 0.24)';
        ctx.lineWidth = 0.85;
        ctx.font = '11px "Segoe UI Variable Text", "Microsoft YaHei UI", sans-serif';
        ctx.textAlign = 'center';
        ctx.textBaseline = 'middle';
        for (const con of constellationData) {
          let sumX = 0, sumY = 0, visCount = 0;
          for (const chain of con.polylines) {
            ctx.beginPath();
            let started = false;
            for (const dir of chain) {
              const p = projectDir(dir);
              if (!p) { started = false; continue; }
              if (p.x >= -20 && p.x <= width + 20 && p.y >= -20 && p.y <= height + 20) {
                sumX += p.x; sumY += p.y; visCount++;
              }
              if (!started) { ctx.moveTo(p.x, p.y); started = true; }
              else ctx.lineTo(p.x, p.y);
            }
            ctx.stroke();
          }
          if (visCount >= 2) {
            const lx = sumX / visCount, ly = sumY / visCount;
            if (lx > 28 && lx < width - 28 && ly > 28 && ly < height - 28) {
              ctx.fillStyle = 'rgba(156, 204, 255, 0.34)';
              ctx.fillText(con.name, lx, ly - 10);
            }
          }
        }
        // 悬停知名亮星时浮现中文星名
        if (hoverPointer) {
          let best = null, bestDist = 26;
          for (const ns of namedStarsData) {
            const p = projectDir(ns.dir);
            if (!p || p.x < 0 || p.x > width || p.y < 0 || p.y > height) continue;
            const d = Math.hypot(p.x - hoverPointer.x, p.y - hoverPointer.y);
            if (d < bestDist) { bestDist = d; best = { ...ns, x: p.x, y: p.y }; }
          }
          if (best) {
            const label = `✦ ${best.name} · ${best.con}`;
            ctx.font = '12px "Segoe UI Variable Text", "Microsoft YaHei UI", sans-serif';
            const tw = ctx.measureText(label).width;
            const bx = clamp(best.x + 12, 10, width - tw - 24);
            const by = clamp(best.y - 26, 12, height - 30);
            ctx.strokeStyle = 'rgba(182, 224, 255, 0.65)';
            ctx.lineWidth = 1;
            ctx.beginPath();
            ctx.arc(best.x, best.y, 6, 0, tau);
            ctx.stroke();
            ctx.fillStyle = 'rgba(10, 16, 32, 0.86)';
            ctx.beginPath();
            ctx.roundRect(bx, by, tw + 16, 24, 7);
            ctx.fill();
            ctx.strokeStyle = 'rgba(154, 208, 255, 0.42)';
            ctx.stroke();
            ctx.fillStyle = '#e8f3ff';
            ctx.textAlign = 'left';
            ctx.fillText(label, bx + 8, by + 12);
          }
        }
        ctx.restore();
      }

      // 偶发深空流星（克制频次，赋予星盘空间纵深与呼吸感；支持 /meteor 流星雨彩蛋）
      if (!reducedMotion && width > 320) {
        if (meteorBurstRemaining > 0 && clock >= nextBurstAt && shootingStars.length < 10) {
          spawnShootingStar();
          meteorBurstRemaining--;
          nextBurstAt = clock + 95 + Math.random() * 140;
        } else if (clock >= nextMeteorAt && shootingStars.length < 2) {
          spawnShootingStar();
          nextMeteorAt = clock + 4600 + Math.random() * 5200;
        }
        for (let i = shootingStars.length - 1; i >= 0; i--) {
          const m = shootingStars[i];
          const age = clock - m.born;
          if (age >= m.life) { shootingStars.splice(i, 1); continue; }
          const p = age / m.life;
          const fade = Math.sin(p * Math.PI);
          const sec = age / 1000;
          const hx = m.startX + m.vx * sec;
          const hy = m.startY + m.vy * sec;
          const norm = Math.hypot(m.vx, m.vy) || 1;
          const tail = m.length * (0.45 + 0.55 * fade);
          const tx = hx - (m.vx / norm) * tail;
          const ty = hy - (m.vy / norm) * tail;
          const grad = ctx.createLinearGradient(tx, ty, hx, hy);
          grad.addColorStop(0, `rgba(${m.hue}, 0)`);
          grad.addColorStop(0.65, `rgba(${m.hue}, ${(0.28 * fade).toFixed(3)})`);
          grad.addColorStop(1, `rgba(246, 250, 255, ${(0.88 * fade).toFixed(3)})`);
          ctx.save();
          ctx.strokeStyle = grad;
          ctx.lineWidth = 1.35;
          ctx.lineCap = 'round';
          ctx.beginPath();
          ctx.moveTo(tx, ty);
          ctx.lineTo(hx, hy);
          ctx.stroke();
          ctx.globalAlpha = 0.75 * fade;
          point(ctx, hx, hy, 2.2, '#ffffff');
          ctx.restore();
        }
      }

      // 星盘中心微弱深空星云光晕
      const nebR = Math.min(width, height) * .48;
      ctx.globalAlpha = .4;
      ctx.drawImage(nebula, centerPoint.x - nebR, centerPoint.y - nebR, nebR * 2, nebR * 2);
      ctx.globalAlpha = 1;
    }

    function drawFrame(now) {
      frameRequest = 0;
      if (paused() || width < 2 || height < 2) {
        lastTime = nextFrameAt = 0;
        return;
      }
      const interactive = pointer || viewTransition || cameraReset;
      const fps = interactive ? 60 : !windowActive ? 12 : busy || activeFlows.length ? 30 : reading || focused ? 20 : 60;
      if (!reducedMotion && !interactive && now + 1 < nextFrameAt) {
        request();
        return;
      }
      const interval = 1000 / fps;
      // Preserve fractional timing across 90/120/144 Hz refresh intervals.
      nextFrameAt = interactive || nextFrameAt > now + 1 || nextFrameAt < now - interval
        ? now + interval : nextFrameAt + interval;
      const dt = lastTime ? Math.min(120, now - lastTime) : 0;
      lastTime = now;
      clock += dt;
      if (!reducedMotion) surfaceClock += dt * (focused ? .30 : reading ? .65 : 1);
      if (activeFlows.length) {
        activeFlows = activeFlows.filter(f => !f.duration || clock - f.start < f.duration);
      }
      if (!reducedMotion) {
        orbitAngle = (orbitAngle + dt * (focused ? 0.000004 : reading ? 0.000012 : 0.000035)) % tau;
        if (!dotHovered) dotAngle = (dotAngle + dt * (tau / 13500)) % tau;
      }
      if (cameraReset) {
        const { from, start } = cameraReset;
        const progress = clamp((clock - start) / 520, 0, 1);
        const eased = progress * progress * (3 - 2 * progress);
        const rawDepth = normalizeVec(combine(from.depth, initialCamera.depth, 1 - eased, eased));
        const rawUp = combine(from.up, initialCamera.up, 1 - eased, eased);
        const right = normalizeVec(crossVec(rawUp, rawDepth));
        const up = normalizeVec(crossVec(rawDepth, right));
        camera.right = right;
        camera.up = up;
        camera.depth = rawDepth;
        camera.zoom = from.zoom + (initialCamera.zoom - from.zoom) * eased;
        if (progress === 1) {
          camera.right = [...initialCamera.right];
          camera.up = [...initialCamera.up];
          camera.depth = [...initialCamera.depth];
          camera.zoom = initialCamera.zoom;
          cameraReset = null;
        }
      }
      if (viewTransition) {
        const { from, to, start } = viewTransition;
        const progress = clamp((clock - start) / 680, 0, 1);
        const eased = progress * progress * (3 - 2 * progress);
        view = {
          cx: from.cx + (to.cx - from.cx) * eased,
          cy: from.cy + (to.cy - from.cy) * eased,
          scale: from.scale + (to.scale - from.scale) * eased,
          point: combine(from.point, to.point, 1 - eased, eased)
        };
        if (progress === 1) viewTransition = null;
      }
      const observe = projection(view, camera);
      const revolve = systemRotation(orbitAngle);
      const anchor = observe(revolve(view.point));
      const project = vertex => {
        const point = observe(revolve(vertex));
        point.x += view.cx - anchor.x;
        point.y += view.cy - anchor.y;
        return point;
      };
      points = vertices.map((vertex, index) => {
        const p = project(vertex);
        return { ...p, index, r: p.scale * [0.264, 0.241, 0.230, 0.233][index] };
      });
      ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
      ctx.clearRect(0, 0, width, height);
      drawAmbientSpace(project(origin));
      for (const { x, y, r, index } of points) {
        const glowRadius = r * (index === 3 ? 1.88 : 2.02);
        ctx.drawImage(halos[index], x - glowRadius, y - glowRadius, glowRadius * 2, glowRadius * 2);
      }
      const layers = orbitSegments(project).concat(points);
      layers.sort((a, b) => b.depth - a.depth);
      drawRingSegments(layers.filter(layer => !('r' in layer) && layer.depth > 0));
      for (const [from, to] of edges) {
        const hasActiveOnEdge = activeFlows.some(f => (f.from === from && f.to === to) || (f.to === from && f.from === to));
        if (hasActiveOnEdge) continue;
        drawLink(from, to);
      }
      const drawnPairs = new Set();
      for (const flow of activeFlows) {
        if (flow.from === flow.to) continue;
        const key = `${flow.from}->${flow.to}`;
        if (drawnPairs.has(key)) continue;
        drawnPairs.add(key);
        drawLink(flow.from, flow.to);
      }
      let foreground = [];
      for (const layer of layers) {
        if ('r' in layer) {
          drawRingSegments(foreground);
          foreground = [];
          drawPlanet(layer);
        } else if (layer.depth <= 0) foreground.push(layer);
      }
      drawRingSegments(foreground);
      drawCodexDotLabel();
      positionLabels(labels, points, width, height, clock, reducedMotion);
      if (!reducedMotion || viewTransition || cameraReset) request();
    }

    function paused() {
      return hostPaused || document.hidden || (modalOpen && points.length > 0);
    }

    function request() {
      if (frameRequest || paused()) return;
      frameRequest = requestAnimationFrame(drawFrame);
    }

    function syncRendering() {
      cancelAnimationFrame(frameRequest);
      frameRequest = lastTime = nextFrameAt = 0;
      request();
    }

    document.addEventListener('visibilitychange', syncRendering);
    document.addEventListener('tetra-render-state', ({ detail }) => {
      hostPaused = detail.paused;
      windowActive = detail.active;
      syncRendering();
    });
    document.addEventListener('tetra-member-states', ({ detail }) => {
      busy = detail.busyCounts.some(count => count > 0);
      nextFrameAt = 0;
      request();
    });
    const dialogObserver = new MutationObserver(() => {
      modalOpen = Boolean(document.querySelector('dialog[open]'));
      syncRendering();
    });
    dialogObserver.observe(document.body, { subtree: true, attributes: true, attributeFilter: ['open'] });
    motionPreference.addEventListener('change', event => {
      reducedMotion = event.matches;
      starTime = -Infinity;
      if (reducedMotion) {
        shootingStars.length = 0;
        activeFlows = activeFlows.filter(flow => !flow.duration);
        if (cameraReset) resetCamera();
        if (viewTransition) resize(true);
      }
      syncRendering();
    });
    window.addEventListener('focus', () => { windowActive = true; syncRendering(); });

    canvas.addEventListener('pointerdown', e => {
      if (!e.isPrimary || e.button !== 0) return;
      e.preventDefault();
      canvas.focus({ preventScroll: true });
      cameraReset = null;
      pointer = { id: e.pointerId, x: e.clientX, y: e.clientY, startX: e.clientX, startY: e.clientY, moved: false };
      canvas.setPointerCapture(e.pointerId);
    });
    function movePointer(e) {
      if (pointer?.id !== e.pointerId) return;
      if (Math.hypot(e.clientX - pointer.startX, e.clientY - pointer.startY) > 5) pointer.moved = true;
      if (pointer.moved) {
        cameraReset = null;
        turnCamera(camera, e.clientX - pointer.x, e.clientY - pointer.y);
        syncCursor();
      }
      pointer.x = e.clientX;
      pointer.y = e.clientY;
      request();
    }
    canvas.addEventListener('pointermove', e => {
      if (pointer) return;
      const rect = canvas.getBoundingClientRect();
      hoverPointer = { x: e.clientX - rect.left, y: e.clientY - rect.top };
      const overDot = hitDotAt(e.clientX, e.clientY);
      const hit = overDot ? null : hitPlanetAt(e.clientX, e.clientY);
      const next = hit ? hit.index : -1;
      if (overDot !== dotHovered || next !== hovered) {
        dotHovered = overDot;
        hovered = next;
        syncCursor();
        nextFrameAt = 0;
        request();
      } else if (constellationsEnabled) {
        nextFrameAt = 0;
        request();
      }
    });
    canvas.addEventListener('pointerleave', () => {
      hoverPointer = null;
      if (hovered !== -1 || dotHovered) {
        hovered = -1;
        dotHovered = false;
        syncCursor();
        request();
      } else if (constellationsEnabled) {
        request();
      }
    });
    canvas.addEventListener('dblclick', e => {
      if (hitDotAt(e.clientX, e.clientY) || hitPlanetAt(e.clientX, e.clientY)) return;
      resetCamera();
    });
    canvas.addEventListener('contextmenu', e => {
      if (hitDotAt(e.clientX, e.clientY)) {
        e.preventDefault();
        document.dispatchEvent(new CustomEvent('tetra-open-dot', { detail: { x: e.clientX, y: e.clientY } }));
        return;
      }
      const hit = hitPlanetAt(e.clientX, e.clientY);
      if (!hit) return;
      e.preventDefault();
      document.dispatchEvent(new CustomEvent('tetra-planet-context', {
        detail: { index: hit.index, x: e.clientX, y: e.clientY }
      }));
    });
    window.addEventListener('pointermove', movePointer);
    window.addEventListener('pointerup', e => {
      if (pointer?.id !== e.pointerId) return;
      movePointer(e);
      if (!pointer.moved) {
        if (hitDotAt(e.clientX, e.clientY)) {
          document.dispatchEvent(new CustomEvent('tetra-open-dot', { detail: { x: e.clientX, y: e.clientY } }));
        } else {
          const hit = hitPlanetAt(e.clientX, e.clientY);
          if (hit) onPick(hit.index);
        }
      }
      pointer = null;
      syncCursor();
    });
    window.addEventListener('pointercancel', e => {
      if (pointer?.id === e.pointerId) { pointer = null; syncCursor(); }
    });
    window.addEventListener('blur', () => { windowActive = false; syncRendering(); pointer = null; hovered = -1; dotHovered = false; syncCursor(); });
    canvas.parentElement.addEventListener('wheel', e => {
      e.preventDefault();
      cameraReset = null;
      nextFrameAt = 0;
      const units = e.deltaMode === 1 ? 16 : e.deltaMode === 2 ? height : 1;
      camera.zoom = clamp(camera.zoom * Math.exp(-e.deltaY * units * 0.0014), 0.66, 1.55);
      request();
    }, { passive: false });
    canvas.addEventListener('keydown', e => {
      const keys = ['+','-'];
      if (!keys.includes(e.key)) return;
      e.preventDefault();
      cameraReset = null;
      if (e.key === '+') camera.zoom = clamp(camera.zoom + 0.1, 0.66, 1.55);
      if (e.key === '-') camera.zoom = clamp(camera.zoom - 0.1, 0.66, 1.55);
      request();
    });
    function toggleConstellations(forceState) {
      constellationsEnabled = typeof forceState === 'boolean' ? forceState : !constellationsEnabled;
      try { localStorage.setItem('tetra-constellations', constellationsEnabled ? '1' : '0'); } catch { /* ignore */ }
      nextFrameAt = 0;
      request();
      document.dispatchEvent(new CustomEvent('tetra-constellations-changed', { detail: { enabled: constellationsEnabled } }));
      return constellationsEnabled;
    }

    function triggerMeteorShower(count = 14) {
      if (reducedMotion) return;
      meteorBurstRemaining = Math.min(20, Math.max(4, Number(count) || 14));
      nextBurstAt = clock;
      nextFrameAt = 0;
      request();
    }

    document.addEventListener('tetra-toggle-constellations', e => {
      toggleConstellations(typeof e.detail?.enabled === 'boolean' ? e.detail.enabled : undefined);
    });
    document.addEventListener('tetra-meteor-shower', e => {
      triggerMeteorShower(e.detail?.count ?? 14);
    });
    window.tetraOrbitControl = {
      get projectedPlanets() {
        const rect = canvas.getBoundingClientRect();
        return points.map(({ index, x, y }) => ({ index, x: rect.left + x, y: rect.top + y }));
      },
      get projectedDot() {
        if (!dotState) return null;
        const rect = canvas.getBoundingClientRect();
        return { x: rect.left + dotState.x, y: rect.top + dotState.y, r: dotState.r, clickable: dotState.clickable, front: dotState.front };
      },
      toggleConstellations,
      get constellations() { return constellationsEnabled; },
      triggerMeteorShower
    };

    window.addEventListener('keydown', e => {
      if (e.ctrlKey || e.altKey || e.metaKey) return;
      const tag = document.activeElement?.tagName;
      if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || document.activeElement?.isContentEditable) return;
      if (document.querySelector('dialog[open]')) return;
      if (e.key === 'r' || e.key === 'R') {
        e.preventDefault();
        resetCamera();
      } else if (e.key === 'c' || e.key === 'C') {
        e.preventDefault();
        toggleConstellations();
      }
    });
    syncCursor();
    resize();
    document.dispatchEvent(new CustomEvent('tetra-constellations-changed', { detail: { enabled: constellationsEnabled } }));
    return {
      setFocused(value) { focused = value; request(); },
      setReading(value) { reading = value; request(); },
      setSelected(value) { selected = value; request(); },
      focusPlanet,
      resetCamera,
      setActive(value) {
        activeFlows = value ? [{ ...value, start: clock }] : [];
        request();
      },
      flash(value) {
        if (reducedMotion || paused()) return;
        const next = { ...value, start: clock, duration: value.duration ?? 1700 };
        activeFlows = activeFlows.filter(f => !(f.from === next.from && f.to === next.to));
        activeFlows.push(next);
        request();
      }
    };
  }
  window.createTetraOrbit = createOrbit;
})();



