(() => {
  'use strict';

  const tau = Math.PI * 2;
  const size = 256, mapWidth = 640, mapHeight = 320;
  const clamp = x => Math.max(0, Math.min(1, x));
  const mix = (a, b, t) => a + (b - a) * t;
  const smooth = (low, high, x) => {
    const t = clamp((x - low) / (high - low));
    return t * t * (3 - 2 * t);
  };
  const fract = x => x - Math.floor(x);

  function hash(x, y, seed) {
    let n = Math.imul(x + 381, 374761393) ^ Math.imul(y + 197, 668265263) ^ Math.imul(seed, 1442695041);
    n = Math.imul(n ^ (n >>> 13), 1274126177);
    return ((n ^ (n >>> 16)) >>> 0) / 4294967295;
  }

  // Wrap longitude at every octave so the surface rotates seamlessly.
  function noise(u, v, period, seed) {
    const px = fract(u) * period, py = v * period;
    const x = Math.floor(px), y = Math.floor(py), tx = fract(px), ty = fract(py);
    const sx = tx * tx * (3 - 2 * tx), sy = ty * ty * (3 - 2 * ty);
    const next = (x + 1) % period;
    return mix(mix(hash(x, y, seed), hash(next, y, seed), sx),
      mix(hash(x, y + 1, seed), hash(next, y + 1, seed), sx), sy);
  }

  function fbm(u, v, p, seed) {
    return noise(u, v, p, seed) * .50 + noise(u, v, p * 2, seed + 5) * .26 +
      noise(u, v, p * 4, seed + 9) * .15 + noise(u, v, p * 8, seed + 13) * .09;
  }

  // 0: 哈基米 (Gemini) - 紫晶星海：深邃紫海镜面反光、青紫浅滩、细腻旋涡云与云影
  function ocean(u, v) {
    const warp = fbm(u, v * .55, 5, 6);
    const continent = fbm(u + warp * .14, v * .76, 6, 12);
    const detail = fbm(u + .03 * warp, v * .9, 18, 19);
    const land = smooth(.50, .59, continent + (detail - .5) * .12);
    const mountain = smooth(.62, .80, continent + detail * .18) * land;
    const shallows = smooth(.41, .515, continent) * (1 - land);
    const coastGlow = smooth(.46, .51, continent) * (1 - land);

    const cloudWarp = .042 * Math.sin(u * tau * 2 + v * 5);
    const cloudField = fbm(u + warp * .11, v * .74 + cloudWarp, 13, 25);
    const cloudShadowField = fbm(u + .009 + warp * .11, v * .74 + .008 + cloudWarp, 13, 25);
    const cloud = smooth(.54, .75, cloudField) * .88;
    const cloudShadow = smooth(.55, .74, cloudShadowField) * .28 * (1 - cloud);
    const polarIce = smooth(.80, .95, Math.abs(v - .5) * 2 + (detail - .5) * .14);

    let r = mix(24 + 24 * warp, 98 + 42 * detail, land) + mountain * 48 + shallows * 34;
    let g = mix(17 + 20 * warp, 64 + 34 * detail, land) + mountain * 34 + shallows * 48 + coastGlow * 28;
    let b = mix(78 + 56 * warp, 168 + 44 * detail, land) + mountain * 58 + shallows * 68 + coastGlow * 34;

    r = mix(r, 206, polarIce * .72) * (1 - cloudShadow);
    g = mix(g, 198, polarIce * .72) * (1 - cloudShadow);
    b = mix(b, 246, polarIce * .78) * (1 - cloudShadow);

    r = mix(r, 232, cloud);
    g = mix(g, 224, cloud);
    b = mix(b, 255, cloud);

    const specMask = (1 - land) * (1 - cloud * .85) * (1 - polarIce * .6) * .92;
    const emissive = coastGlow * (1 - cloud) * .22;
    return [r, g, b, emissive, specMask];
  }

  // 1: 大白龙 (Codex) - 精密航空钛银星核：大板块拉丝装甲、克制色差、冰青量子导光槽
  function alloy(u, v) {
    const latCount = 10;
    const row = Math.min(latCount - 1, Math.floor(v * latCount));
    const colCount = (row === 0 || row === latCount - 1) ? 8 : 14;
    const layer = u * colCount + (row % 2) * .5;
    const x = fract(layer), y = fract(v * latCount);
    const cell = hash(Math.floor(layer) % colCount, row, 47);

    // 克制的面板色差，彻底消除“迪斯科灯球”花哨感
    const seamDist = Math.min(x, 1 - x, y, 1 - y);
    const majorSeam = 1 - smooth(.008, .026, seamDist);
    const subSeam = (1 - smooth(.005, .016, Math.abs(x - .5))) * (cell > .45 ? .45 : 0);
    const seam = Math.min(1, majorSeam + subSeam);

    const brushed = (noise(u, v * .08, 320, 48) - .5) * 14 + (noise(u, v, 36, 49) - .5) * 12;
    const panelTone = 148 + (cell - .5) * 28 + brushed;
    const topBevel = smooth(.93, .985, y) * (1 - majorSeam) * 26;
    const bottomRecess = (1 - smooth(.015, .075, y)) * 22;
    const base = (panelTone + topBevel - bottomRecess) * (1 - seam * .52);

    // 赤道双导光环 + 极区观测环 + 少量精密电路节点
    const eqRing = Math.max(
      1 - smooth(.003, .011, Math.abs(v - .482)),
      1 - smooth(.003, .011, Math.abs(v - .518))
    ) * (1 - smooth(.46, .50, Math.abs(x - .5)) * .35);
    const polarRing = Math.max(
      1 - smooth(.0025, .009, Math.abs(v - .205)),
      1 - smooth(.0025, .009, Math.abs(v - .795))
    ) * .72;
    const trace = (cell > .62 && x > .18 && x < .82 && Math.abs(y - .48) < .020) ? .68 : 0;
    const nodeDot = (cell > .54 && Math.hypot(x - .78, y - .74) < .055) ? .85 : 0;
    const light = clamp(Math.max(eqRing * .92, polarRing, trace, nodeDot));

    const r = base * .97 + light * 74;
    const g = base * 1.00 + light * 122;
    const b = base * 1.06 + light * 158;
    const specMask = (1 - seam * .85) * (.68 + cell * .26);
    return [r, g, b, light * .95, specMask];
  }

  // 2: 大肥鱼 (DSH) - 冰蓝气态巨星：多层湍流云带、立体大蓝斑风暴眼与极区深蓝帽
  function giant(u, v) {
    const swirl = fbm(u, v * 2.6, 7, 54);
    const jet = fbm(u + swirl * .04, v * 5.2, 16, 58);
    const fine = fbm(u - swirl * .03, v * 8.5, 28, 63);

    const stormX = (fract(u - .60 + .5) - .5) * 13.5, stormY = (v - .56) * 21.0;
    const dist = Math.hypot(stormX, stormY);
    const stormEnv = Math.exp(-dist * dist * 1.15);
    const stormCore = Math.exp(-dist * dist * 4.8);
    const stormRing = Math.exp(-Math.pow((dist - .72) * 3.1, 2));
    const vortex = Math.cos(Math.atan2(stormY, stormX) * 2 + dist * 10.5);

    const lat = v + .046 * (swirl - .5) + .018 * (jet - .5) + .032 * stormEnv * vortex;
    const bandA = .5 + .26 * Math.sin(lat * 36) + .12 * Math.sin(lat * 88 + swirl * 3.2);
    const bandB = .5 + .30 * Math.cos(lat * 19 - .8);
    const polarCap = smooth(.76, .97, Math.abs(v - .5) * 2);

    const brightBand = smooth(.42, .84, bandA + (jet - .5) * .34 + (fine - .5) * .18);
    const frostBand = smooth(.64, .92, bandA * .65 + bandB * .35 + (fine - .45) * .25);

    let r = mix(18, 96, brightBand) + frostBand * 92;
    let g = mix(42, 152, brightBand) + frostBand * 78;
    let b = mix(106, 224, brightBand) + frostBand * 36;

    // 极区深邃靛蓝
    r = mix(r, 24, polarCap * .68);
    g = mix(g, 38, polarCap * .62);
    b = mix(b, 96, polarCap * .45);

    // 大蓝斑风暴眼：亮青旋涡环 + 深钴核心
    r = mix(r, 158, stormRing * .62) - stormCore * 24;
    g = mix(g, 224, stormRing * .72) + stormCore * 14;
    b = mix(b, 255, stormRing * .80) + stormCore * 28;

    const emissive = stormRing * .18;
    const specMask = .20 + frostBand * .16;
    return [r, g, b, emissive, specMask];
  }

  // 3: 大小姐 (Claude) - 黑曜熔岩曜星：玄武岩冷硬地壳 + 白金/亮金/熔橙三级炽热岩浆脉络
  function volcanic(u, v) {
    const warp = fbm(u, v * .84, 7, 71);
    const crust = fbm(u + .075 * warp, v + .072 * warp, 20, 77);
    const micro = fbm(u + .02 * crust, v * 1.1, 42, 81);
    const tectonic = warp * .66 + crust * .34;

    const ridgeDist = Math.abs(tectonic - .505);
    const ridgeDist2 = Math.abs(fbm(u + .33, v * .92, 11, 88) - .51);
    const coreLava = (1 - smooth(.003, .014, ridgeDist)) * smooth(.30, .58, crust);
    const midLava = (1 - smooth(.010, .036, ridgeDist)) * smooth(.28, .62, crust);
    const fineVein = (1 - smooth(.002, .011, ridgeDist2)) * smooth(.48, .72, warp) * .78;
    const heatHalo = (1 - smooth(.022, .115, ridgeDist)) * smooth(.32, .68, warp);

    const lavaHot = clamp(coreLava + fineVein * .65);
    const lavaWarm = clamp(Math.max(midLava, fineVein));

    // 玄武岩暗壳：带微妙冷紫岩理，拉高与岩浆的冷暖反差
    const rock = smooth(.22, .78, crust * .65 + micro * .35);
    let r = 28 + 56 * rock + heatHalo * 68;
    let g = 21 + 28 * rock + heatHalo * 24;
    let b = 27 + 22 * rock + heatHalo * 8;

    // 熔橙外焰 -> 亮金中焰 -> 白金炽核
    r = mix(r, 242, lavaWarm * .86) + lavaHot * 58;
    g = mix(g, 118, lavaWarm * .84) + lavaHot * 134;
    b = mix(b, 32, lavaWarm * .72) + lavaHot * 145;

    const emissive = clamp(lavaHot * 1.0 + lavaWarm * .55 + heatHalo * .16);
    const specMask = (1 - lavaWarm) * (.18 + rock * .26);
    return [r, g, b, emissive, specMask];
  }

  const surfaces = [ocean, alloy, giant, volcanic];
  const alphas = new Uint8Array(size * size);
  const lon = new Uint16Array(size * size), lat = new Uint32Array(size * size);
  const lighting = new Float32Array(size * size);
  const ndoth = new Float32Array(size * size);
  const fresnel = new Float32Array(size * size);
  const terminator = new Float32Array(size * size);

  // 归一化主光源方向（左上偏前）与半角向量（用于 Blinn-Phong 高光）
  const lx = -0.46, ly = -0.44, lz = 0.771;
  const hx = lx, hy = ly, hz = lz + 1;
  const hLen = Math.hypot(hx, hy, hz);
  const nhx = hx / hLen, nhy = hy / hLen, nhz = hz / hLen;

  for (let y = 0; y < size; y++) {
    for (let x = 0; x < size; x++) {
      const px = (x + .5 - size / 2) / (size / 2 - 1.5);
      const py = (y + .5 - size / 2) / (size / 2 - 1.5);
      const r = Math.hypot(px, py);
      if (r >= 1) continue;
      const i = y * size + x;
      const z = Math.sqrt(1 - r * r);
      const ty = py * .968 + px * .11 + z * .225;
      const tz = z * .974 - py * .226;
      lon[i] = Math.floor(fract(.5 + Math.atan2(px, tz) / tau) * mapWidth);
      lat[i] = Math.max(0, Math.min(mapHeight - 1, Math.floor((.5 + Math.asin(Math.max(-1, Math.min(1, ty))) / Math.PI) * mapHeight))) *
        mapWidth;
      alphas[i] = Math.round(clamp((1 - r) * (size / 2 - 1.5)) * 255);

      const ndotl = px * lx + py * ly + z * lz;
      const lit = smooth(-.24, .96, ndotl);
      lighting[i] = lit;
      ndoth[i] = Math.max(0, px * nhx + py * nhy + z * nhz);
      fresnel[i] = Math.pow(1 - z, 2.75) * (.22 + .78 * lit);
      terminator[i] = 4 * lit * (1 - lit);
    }
  }

  // 每颗星球的专属物理渲染参数：暗部反光色、大气散射色、高光幂次与强度
  const profiles = [
    // 0 哈基米：深紫蓝暗部反光 + 亮紫蓝大气 + 海洋清澈高光
    { ambient: [20, 16, 48], atmo: [178, 152, 255], term: [98, 128, 255], specPow: 24, specGain: 92, atmoGain: .64, emisGain: 48 },
    // 1 大白龙：冷银靛暗部反光 + 冰白边缘 + 锐利金属高光
    { ambient: [22, 30, 52], atmo: [208, 232, 255], term: [120, 178, 240], specPow: 30, specGain: 125, atmoGain: .42, emisGain: 95 },
    // 2 大肥鱼：深海蓝暗部反光 + 冰青大气瑞利散射 + 柔和云顶高光
    { ambient: [14, 26, 58], atmo: [122, 214, 255], term: [74, 156, 245], specPow: 14, specGain: 48, atmoGain: .72, emisGain: 42 },
    // 3 大小姐：玄武岩微冷暗部 + 暖琥珀热晕 + 炽热自发光穿透暗面
    { ambient: [20, 14, 28], atmo: [255, 146, 78], term: [215, 76, 36], specPow: 18, specGain: 46, atmoGain: .56, emisGain: 128 }
  ];

  window.createTetraPlanetMaterial = (index, color) => {
    const albedo = new Uint8ClampedArray(mapWidth * mapHeight * 3);
    const extra = new Uint8Array(mapWidth * mapHeight * 2);
    const surface = surfaces[index];
    for (let y = 0; y < mapHeight; y++) {
      for (let x = 0; x < mapWidth; x++) {
        const [r, g, b, emissive, specMask] = surface(x / mapWidth, y / mapHeight);
        const p3 = (y * mapWidth + x) * 3;
        albedo[p3] = r;
        albedo[p3 + 1] = g;
        albedo[p3 + 2] = b;
        const p2 = (y * mapWidth + x) * 2;
        extra[p2] = Math.round(clamp(emissive) * 255);
        extra[p2 + 1] = Math.round(clamp(specMask) * 255);
      }
    }

    const prof = profiles[index];
    // 预先按当前星球的高光指数缓存逐像素高光强度，避免每帧 Math.pow
    const specLut = new Float32Array(size * size);
    for (let i = 0; i < alphas.length; i++) {
      if (alphas[i] === 0) continue;
      specLut[i] = Math.pow(ndoth[i], prof.specPow) * (.25 + .75 * lighting[i]) * prof.specGain;
    }

    const texture = document.createElement('canvas');
    texture.width = texture.height = size;
    const ctx = texture.getContext('2d');
    const pixels = ctx.createImageData(size, size);
    const periods = [44_000, 56_000, 34_000, 39_000];
    let rendered = -1;

    return clock => {
      const step = Math.floor(((clock / periods[index] + [0.08, 0.19, 0.04, 0.31][index]) % 1) * mapWidth);
      if (step === rendered) return texture;
      rendered = step;
      const data = pixels.data;
      const amb = prof.ambient, atmo = prof.atmo, term = prof.term;
      const atmoGain = prof.atmoGain, emisGain = prof.emisGain;

      for (let i = 0; i < alphas.length; i++) {
        const a = alphas[i];
        if (a === 0) continue;
        const mapIdx = lat[i] + (lon[i] + step) % mapWidth;
        const p3 = mapIdx * 3;
        const p2 = mapIdx * 2;
        const lit = lighting[i];
        const emis = extra[p2] / 255;
        const specVal = specLut[i] * (extra[p2 + 1] / 255);
        const rim = fresnel[i] * atmoGain;
        const tBand = terminator[i] * .12;
        const shade = (index === 3 ? .18 : .16) + .96 * lit;
        const ambWeight = (1 - lit) * .42;
        const emisLift = emis * (1 - lit * .35);
        const k = i * 4;

        const r0 = albedo[p3], g0 = albedo[p3 + 1], b0 = albedo[p3 + 2];
        data[k]     = r0 * shade + amb[0] * ambWeight + term[0] * tBand + atmo[0] * rim + specVal + (index === 3 ? emisLift * emisGain : emisLift * emisGain * .68);
        data[k + 1] = g0 * shade + amb[1] * ambWeight + term[1] * tBand + atmo[1] * rim + specVal * 1.02 + (index === 3 ? emisLift * emisGain * .62 : emisLift * emisGain * .94);
        data[k + 2] = b0 * shade + amb[2] * ambWeight + term[2] * tBand + atmo[2] * rim + specVal * 1.08 + (index === 3 ? emisLift * emisGain * .28 : emisLift * emisGain * 1.15);
        data[k + 3] = a;
      }
      ctx.putImageData(pixels, 0, 0);
      return texture;
    };
  };

  // 512px 高精卡西尼冰晶行星环（含真实星球后半段投影）
  window.createTetraDustRing = () => [false, true].map(front => {
    const texSize = 512, half = texSize / 2;
    const texture = document.createElement('canvas');
    texture.width = texture.height = texSize;
    const ctx = texture.getContext('2d');
    ctx.translate(half, half);
    const firstAngle = front ? 0 : Math.PI;
    const lastAngle = firstAngle + Math.PI;

    const shade = ctx.createLinearGradient(-210, -76, 210, 56);
    shade.addColorStop(0, '#d2ecff');
    shade.addColorStop(.26, '#7cb7ec');
    shade.addColorStop(.52, '#b9ceff');
    shade.addColorStop(.76, '#5685b8');
    shade.addColorStop(1, '#395a88');

    for (let band = 0; band < 78; band++) {
      const t = band / 77;
      const r = 138 + 82 * t;
      const innerFade = smooth(0, .14, t);
      const outerFade = 1 - smooth(.74, 1, t);
      // 主卡西尼环缝 + 外Encke细缝
      const cassini = 1 - .94 * (1 - smooth(.012, .050, Math.abs(t - .54)));
      const encke = 1 - .68 * (1 - smooth(.004, .016, Math.abs(t - .80)));
      const density = .42 + .32 * Math.sin(t * 25) + .26 * hash(band, 5, 83);
      ctx.globalAlpha = innerFade * outerFade * cassini * encke * density * (front ? .58 : .38);
      ctx.strokeStyle = shade;
      ctx.lineWidth = 1.55;
      ctx.beginPath();
      ctx.ellipse(0, 0, r, r * .33, 0, firstAngle, lastAngle);
      ctx.stroke();
    }

    // 环面冰晶高光微粒
    for (let grain = 0; grain < 840; grain++) {
      const theta = firstAngle + Math.PI * hash(grain, 3, 83);
      const t = hash(grain, 9, 84);
      if (Math.abs(t - .54) < .042 || Math.abs(t - .80) < .012) continue;
      const r = 138 + t * 82;
      const drift = hash(grain, 21, 86) - .5;
      const opacity = smooth(.08, .28, t) * (1 - smooth(.68, .99, t));
      const dot = .45 + hash(grain, 15, 85) * 1.05;
      ctx.fillStyle = grain % 3 === 0 ? '#e8f6ff' : '#a8d5ff';
      ctx.globalAlpha = opacity * (front ? .60 : .34) * (1 - .38 * Math.cos(theta));
      ctx.fillRect(r * Math.cos(theta), r * .33 * Math.sin(theta) + drift * 2.0, dot, dot);
    }

    // 星球投射在后半段星环右侧的柔和阴影，强化真实空间体积
    if (!front) {
      ctx.globalCompositeOperation = 'destination-out';
      const shadow = ctx.createRadialGradient(78, -28, 12, 92, -32, 118);
      shadow.addColorStop(0, 'rgba(0,0,0,0.72)');
      shadow.addColorStop(.55, 'rgba(0,0,0,0.34)');
      shadow.addColorStop(1, 'rgba(0,0,0,0)');
      ctx.fillStyle = shadow;
      ctx.beginPath();
      ctx.arc(92, -32, 118, 0, tau);
      ctx.fill();
      ctx.globalCompositeOperation = 'source-over';
    }
    return texture;
  });
})();
