// unkernel v0.3.0-261207-8a09fc1 js/core/va*.ts, gl-gpu.ts (MIT, Copyright (C) 2026 Pooya Parsa), bundled by scripts/build-viewer-js.sh

// src/va-codec.ts
var VA_BUF = { picture: 0, iqMatrix: 1, bitPlane: 2, sliceParameter: 4, sliceData: 5, huffmanTable: 12, probability: 13 };
function sliceRanges(p) {
  const out = [];
  let params = null;
  for (const b of p.bufs) {
    if (b.type === VA_BUF.sliceParameter) {
      if (b.size < 12) throw new Error(`slice parameters of ${b.size} bytes (VASliceParameterBufferBase is 12)`);
      params = b;
    } else if (b.type === VA_BUF.sliceData) {
      if (!params) {
        out.push(b.data);
        continue;
      }
      const dv = new DataView(params.data.buffer, params.data.byteOffset, params.data.byteLength);
      let total = 0;
      for (let i = 0; i < params.num; i++) {
        const size = dv.getUint32(i * params.size, true), off = dv.getUint32(i * params.size + 4, true);
        if (off + size > b.data.length) throw new Error(`slice ${i}: bytes ${off} to ${off + size} of a slice data buffer of ${b.data.length}`);
        if ((total += size) > b.data.length) throw new Error(`slices of more bytes than their slice data buffer's ${b.data.length}`);
        out.push(b.data.subarray(off, off + size));
      }
      params = null;
    }
  }
  return out;
}
function concat(parts) {
  if (parts.length === 1) return parts[0];
  let n = 0;
  for (const p of parts) n += p.length;
  const out = new Uint8Array(n);
  n = 0;
  for (const p of parts) out.set(p, n), n += p.length;
  return out;
}
var BitWriter = class {
  #out = [];
  #acc = 0;
  #n = 0;
  bit(b) {
    this.#acc = this.#acc << 1 | b & 1;
    if (++this.#n === 8) {
      this.#out.push(this.#acc);
      this.#acc = 0;
      this.#n = 0;
    }
  }
  /** v in `bits` bits (up to 32) */
  u(bits, v) {
    if (!Number.isInteger(v) || v < 0 || v >= 2 ** bits) throw new RangeError(`u(${bits}) of ${v}`);
    for (let i = bits - 1; i >= 0; i--) this.bit(Math.floor(v / 2 ** i) & 1);
  }
  ue(v) {
    if (!Number.isInteger(v) || v < 0 || v > 4294967294) throw new RangeError(`ue(v) of ${v}`);
    const x = v + 1, len = 31 - Math.clz32(x);
    this.u(len, 0);
    this.u(len + 1, x);
  }
  se(v) {
    this.ue(v > 0 ? 2 * v - 1 : -2 * v);
  }
  /** AV1 su(n): n bits, two's complement */
  su(n, v) {
    if (!Number.isInteger(v) || v < -(2 ** (n - 1)) || v >= 2 ** (n - 1)) throw new RangeError(`su(${n}) of ${v}`);
    this.u(n, v < 0 ? v + 2 ** n : v);
  }
  /** AV1 ns(n): v in [0, n) */
  ns(n, v) {
    if (!Number.isInteger(v) || v < 0 || v >= n) throw new RangeError(`ns(${n}) of ${v}`);
    const w = 32 - Math.clz32(n), m = 2 ** w - n;
    if (v < m) return this.u(w - 1, v);
    const t = v + m;
    this.u(w - 1, t >>> 1);
    this.bit(t & 1);
  }
  /** rbsp_trailing_bits (H.264, HEVC) and AV1's trailing_bits */
  trailing() {
    this.bit(1);
    while (this.#n) this.bit(0);
  }
  /** zero bits up to a byte boundary (AV1's byte_alignment) */
  align() {
    while (this.#n) this.bit(0);
  }
  /** whole bytes, at a byte boundary */
  bytes8(d) {
    if (this.#n) throw new Error("not byte aligned");
    for (const b of d) this.#out.push(b);
  }
  get bits() {
    return this.#out.length * 8 + this.#n;
  }
  bytes() {
    if (this.#n) throw new Error("RBSP not byte aligned");
    return Uint8Array.from(this.#out);
  }
};
var BitReader = class {
  #d;
  #pos = 0;
  #end;
  constructor(d) {
    this.#d = d;
    let e = d.length * 8;
    while (e > 0 && !(d[e - 1 >> 3] >> 7 - (e - 1 & 7) & 1)) e--;
    this.#end = e > 0 ? e - 1 : 0;
  }
  get pos() {
    return this.#pos;
  }
  bit() {
    if (this.#pos >= this.#d.length * 8) throw new Error(`cut short (${this.#d.length} bytes)`);
    const b = this.#d[this.#pos >> 3] >> 7 - (this.#pos & 7) & 1;
    this.#pos++;
    return b;
  }
  u(n) {
    let v = 0;
    while (n--) v = v * 2 + this.bit();
    return v;
  }
  /** n bits passed over (throws, as reading them would, when fewer are left) */
  skip(n) {
    if (!(n >= 0) || this.#pos + n > this.#d.length * 8) throw new Error(`cut short (${this.#d.length} bytes)`);
    this.#pos += n;
  }
  ue() {
    let z = 0;
    while (!this.bit()) if (++z > 31) throw new Error("an exp-Golomb code longer than 32 bits");
    return 2 ** z - 1 + this.u(z);
  }
  se() {
    const k = this.ue();
    return k % 2 ? (k + 1) / 2 : -(k / 2);
  }
  /** AV1 su(n) */
  su(n) {
    const v = this.u(n);
    return v >= 2 ** (n - 1) ? v - 2 ** n : v;
  }
  /** AV1 ns(n) */
  ns(n) {
    const w = 32 - Math.clz32(n), m = 2 ** w - n, v = this.u(w - 1);
    return v < m ? v : (v << 1) - m + this.bit();
  }
  /** zero bits to a byte boundary */
  align() {
    while (this.#pos & 7) this.bit();
  }
  /** more_rbsp_data(): bits left before the rbsp_stop_one_bit */
  more() {
    return this.#pos < this.#end;
  }
};
function leb128(v) {
  const out = [];
  do {
    let b = v % 128;
    v = Math.floor(v / 128);
    if (v) b |= 128;
    out.push(b);
  } while (v);
  return out;
}

// src/va-av1.ts
var VA_AV1_PIC_SIZE = 1160;
var VA_AV1_PIC_USED = 1124;
var VA_AV1_SLICE_SIZE = 40;
var VA_AV1_SLICE_USED = 24;
var KEY = 0;
var INTER = 1;
var INTRA_ONLY = 2;
var SWITCH = 3;
var NONE = 7;
var IDENTITY = 0;
var TRANSLATION = 1;
var ROTZOOM = 2;
var AFFINE = 3;
function parseVaAv1PicParams(d) {
  if (d.length < VA_AV1_PIC_USED) throw new Error(`picture parameters of ${d.length} bytes (VADecPictureParameterBufferAV1 is ${VA_AV1_PIC_SIZE})`);
  const dv = new DataView(d.buffer, d.byteOffset, d.byteLength);
  const u8 = (o) => d[o], s8 = (o) => dv.getInt8(o), u16 = (o) => dv.getUint16(o, true), u322 = (o) => dv.getUint32(o, true);
  const bit = (v, at, n = 1) => v >>> at & (1 << n) - 1;
  const seq = u322(4), pic = u322(676), lf = u8(686), qm = u16(704), mc = u322(708), lr = u16(730), segf = u322(84), fg = u322(240);
  const points = (n, vo, so) => Array.from({ length: n }, (_, i) => [u8(vo + i), u8(so + i)]);
  return {
    profile: u8(0),
    orderHintBits: u8(1) + 1,
    bitDepthIdx: u8(2),
    stillPicture: !!bit(seq, 0),
    sb128: !!bit(seq, 1),
    enableFilterIntra: !!bit(seq, 2),
    enableIntraEdge: !!bit(seq, 3),
    enableInterintra: !!bit(seq, 4),
    enableMasked: !!bit(seq, 5),
    enableDualFilter: !!bit(seq, 6),
    enableOrderHint: !!bit(seq, 7),
    enableJntComp: !!bit(seq, 8),
    enableCdef: !!bit(seq, 9),
    mono: !!bit(seq, 10),
    colorRange: !!bit(seq, 11),
    ssx: bit(seq, 12),
    ssy: bit(seq, 13),
    chromaSamplePosition: bit(seq, 14),
    filmGrainPresent: !!bit(seq, 15),
    currentFrame: u322(8),
    displayPicture: u322(12),
    width: u16(32) + 1,
    height: u16(34) + 1,
    refFrameMap: Array.from({ length: 8 }, (_, i) => u322(40 + 4 * i)),
    refFrameIdx: Array.from({ length: 7 }, (_, i) => u8(72 + i)),
    primaryRefFrame: u8(79),
    orderHint: u8(80),
    seg: {
      enabled: !!bit(segf, 0),
      updateMap: !!bit(segf, 1),
      temporalUpdate: !!bit(segf, 2),
      updateData: !!bit(segf, 3),
      data: Array.from({ length: 8 }, (_, i) => Array.from({ length: 8 }, (_2, j) => dv.getInt16(88 + 16 * i + 2 * j, true))),
      mask: Array.from({ length: 8 }, (_, i) => u8(84 + 132 + i))
    },
    grain: {
      apply: !!bit(fg, 0),
      chromaScalingFromLuma: !!bit(fg, 1),
      scalingMinus8: bit(fg, 2, 2),
      arLag: bit(fg, 4, 2),
      arShiftMinus6: bit(fg, 6, 2),
      scaleShift: bit(fg, 8, 2),
      overlap: !!bit(fg, 10),
      clip: !!bit(fg, 11),
      seed: u16(244),
      y: points(Math.min(14, u8(246)), 247, 261),
      cb: points(Math.min(10, u8(275)), 276, 286),
      cr: points(Math.min(10, u8(296)), 297, 307),
      arY: Array.from({ length: 24 }, (_, i) => s8(317 + i)),
      arCb: Array.from({ length: 25 }, (_, i) => s8(341 + i)),
      arCr: Array.from({ length: 25 }, (_, i) => s8(366 + i)),
      cbMult: u8(391),
      cbLumaMult: u8(392),
      cbOffset: u16(394),
      crMult: u8(396),
      crLumaMult: u8(397),
      crOffset: u16(398)
    },
    tileCols: u8(416),
    tileRows: u8(417),
    widthSbs: Array.from({ length: 63 }, (_, i) => u16(418 + 2 * i) + 1),
    heightSbs: Array.from({ length: 63 }, (_, i) => u16(544 + 2 * i) + 1),
    contextUpdateTileId: u16(672),
    frameType: bit(pic, 0, 2),
    showFrame: !!bit(pic, 2),
    showableFrame: !!bit(pic, 3),
    errorRes: !!bit(pic, 4),
    disableCdfUpdate: !!bit(pic, 5),
    screenContent: !!bit(pic, 6),
    forceIntegerMv: !!bit(pic, 7),
    intrabc: !!bit(pic, 8),
    superres: !!bit(pic, 9),
    hpMv: !!bit(pic, 10),
    motionSwitchable: !!bit(pic, 11),
    refFrameMvs: !!bit(pic, 12),
    disableFrameEndUpdateCdf: !!bit(pic, 13),
    uniformTiles: !!bit(pic, 14),
    warpedMotion: !!bit(pic, 15),
    largeScaleTile: !!bit(pic, 16),
    superresDenom: u8(680),
    interpFilter: u8(681),
    lfLevel: [u8(682), u8(683), u8(684), u8(685)],
    sharpness: bit(lf, 0, 3),
    deltaEnabled: !!bit(lf, 3),
    deltaUpdate: !!bit(lf, 4),
    refDeltas: Array.from({ length: 8 }, (_, i) => s8(687 + i)),
    modeDeltas: [s8(695), s8(696)],
    baseQ: u8(697),
    dq: { ydc: s8(698), udc: s8(699), uac: s8(700), vdc: s8(701), vac: s8(702) },
    qm: { using: !!bit(qm, 0), y: bit(qm, 1, 4), u: bit(qm, 5, 4), v: bit(qm, 9, 4) },
    deltaQPresent: !!bit(mc, 0),
    deltaQRes: bit(mc, 1, 2),
    deltaLfPresent: !!bit(mc, 3),
    deltaLfRes: bit(mc, 4, 2),
    deltaLfMulti: !!bit(mc, 6),
    txMode: bit(mc, 7, 2),
    referenceSelect: !!bit(mc, 9),
    reducedTxSet: !!bit(mc, 10),
    skipModePresent: !!bit(mc, 11),
    cdefDampingMinus3: u8(712),
    cdefBits: u8(713),
    cdefY: Array.from({ length: 8 }, (_, i) => u8(714 + i)),
    cdefUv: Array.from({ length: 8 }, (_, i) => u8(722 + i)),
    lrType: [bit(lr, 0, 2), bit(lr, 2, 2), bit(lr, 4, 2)],
    lrUnitShift: bit(lr, 6, 2),
    lrUvShift: bit(lr, 8),
    gm: Array.from({ length: 7 }, (_, i) => ({ type: u322(732 + 56 * i), mat: Array.from({ length: 6 }, (_2, j) => dv.getInt32(732 + 56 * i + 4 + 4 * j, true)) }))
  };
}
function av1TileGroups(p, tileCols) {
  const out = [];
  let count = 0;
  const group = (all, b) => {
    const tiles = [];
    let total = 0;
    for (const params of all) {
      const dv = new DataView(params.data.buffer, params.data.byteOffset, params.data.byteLength);
      const whole = params.num === 1 && params.size > VA_AV1_SLICE_SIZE && params.size % VA_AV1_SLICE_SIZE === 0;
      const stride = whole ? VA_AV1_SLICE_SIZE : params.size, num = whole ? params.size / VA_AV1_SLICE_SIZE : params.num;
      if (num * stride > params.data.byteLength) throw new Error(`slice parameters of ${params.data.byteLength} bytes for ${num} tiles`);
      if ((count += num) > 4096) throw new Error("more than 4096 tiles");
      for (let i = 0; i < num; i++) {
        const o = i * stride, size = dv.getUint32(o, true), off = dv.getUint32(o + 4, true);
        if (off + size > b.data.length) throw new Error(`tile ${tiles.length}: bytes ${off} to ${off + size} of a tile data buffer of ${b.data.length}`);
        if ((total += size) > b.data.length) throw new Error(`tiles of more bytes than their tile data buffer's ${b.data.length}`);
        tiles.push({ idx: dv.getUint16(o + 12, true) * tileCols + dv.getUint16(o + 14, true), data: b.data.subarray(off, off + size) });
      }
    }
    tiles.sort((a, c) => a.idx - c.idx);
    if (tiles.some((t, i) => t.idx !== tiles[0].idx + i)) throw new Error("a tile group whose tiles are not consecutive");
    if (tiles.length) out.push({ start: tiles[0].idx, end: tiles[tiles.length - 1].idx, tiles: tiles.map((t) => t.data) });
  };
  const allParams = p.bufs.filter((b) => b.type === VA_BUF.sliceParameter), allData = p.bufs.filter((b) => b.type === VA_BUF.sliceData);
  for (const b of allParams) if (b.size < VA_AV1_SLICE_USED) throw new Error(`slice parameters of ${b.size} bytes`);
  if (allData.length === 1) {
    if (!allParams.length) throw new Error("tile data without slice parameters");
    group(allParams, allData[0]);
  } else {
    let params = null, data = null;
    for (const b of p.bufs) {
      if (b.type === VA_BUF.sliceParameter) {
        if (data) group([b], data), data = null;
        else params = b;
      } else if (b.type === VA_BUF.sliceData) {
        if (params) group([params], b), params = null;
        else if (data) throw new Error("tile data without slice parameters");
        else data = b;
      }
    }
    if (data) throw new Error("tile data without slice parameters");
  }
  out.sort((a, b) => a.start - b.start);
  return out;
}
function obu(type, payload) {
  const size = leb128(payload.length), out = new Uint8Array(1 + size.length + payload.length);
  out[0] = type << 3 | 2;
  out.set(size, 1);
  out.set(payload, 1 + size.length);
  return out;
}
var OBU_SEQUENCE_HEADER = 1;
var OBU_TEMPORAL_DELIMITER = 2;
var OBU_FRAME_HEADER = 3;
var OBU_TILE_GROUP = 4;
function writeSequenceHeader(s) {
  const w = new BitWriter();
  w.u(3, 0);
  w.u(1, s.stillPicture ? 1 : 0);
  w.u(1, 0);
  w.u(1, 0);
  w.u(1, 0);
  w.u(5, 0);
  w.u(12, 0);
  w.u(5, s.level);
  if (s.level > 7) w.u(1, 0);
  w.u(4, 15);
  w.u(4, 15);
  w.u(16, s.maxWidth - 1);
  w.u(16, s.maxHeight - 1);
  w.u(1, 0);
  w.u(1, s.sb128 ? 1 : 0);
  w.u(1, s.enableFilterIntra ? 1 : 0);
  w.u(1, s.enableIntraEdge ? 1 : 0);
  w.u(1, s.enableInterintra ? 1 : 0);
  w.u(1, s.enableMasked ? 1 : 0);
  w.u(1, 1);
  w.u(1, s.enableDualFilter ? 1 : 0);
  w.u(1, s.enableOrderHint ? 1 : 0);
  if (s.enableOrderHint) {
    w.u(1, s.enableJntComp ? 1 : 0);
    w.u(1, 1);
  }
  w.u(1, 1);
  w.u(1, 1);
  if (s.enableOrderHint) w.u(3, s.orderHintBits - 1);
  w.u(1, 1);
  w.u(1, s.enableCdef ? 1 : 0);
  w.u(1, 1);
  w.u(1, 0);
  w.u(1, 0);
  w.u(1, 0);
  w.u(1, s.colorRange ? 1 : 0);
  w.u(2, s.chromaSamplePosition);
  w.u(1, 1);
  w.u(1, s.filmGrainPresent ? 1 : 0);
  w.trailing();
  return w.bytes();
}
function av1Level(w, h) {
  const LEVELS2 = [[0, 147456, 2048, 1152], [1, 278784, 2816, 1584], [4, 665856, 4352, 2448], [5, 1065024, 5504, 3096], [8, 2359296, 6144, 3456], [12, 8912896, 8192, 4352], [16, 35651584, 16384, 8704]];
  for (const [idx, size, hs, vs] of LEVELS2) if (w * h <= size && w <= hs && h <= vs) return idx;
  return 31;
}
function av1CodecString(level) {
  return `av01.0.${String(level).padStart(2, "0")}M.08`;
}
var tileLog2 = (blk, target) => {
  let k = 0;
  while (blk << k < target) k++;
  return k;
};
function writeSignedSubexpWithRef(w, v, low, high, r) {
  const x = v - low, mx = high - low, rr = r - low;
  if (x < 0 || x >= mx) throw new RangeError(`a global motion parameter ${v} outside [${low}, ${high})`);
  const recenter = (r2, v2) => v2 > 2 * r2 ? v2 : v2 >= r2 ? v2 - r2 << 1 : (r2 - v2 << 1) - 1;
  const sub = rr << 1 <= mx ? recenter(rr, x) : recenter(mx - 1 - rr, mx - 1 - x);
  let i = 0, mk = 0;
  const k = 3;
  for (; ; ) {
    const b2 = i ? k + i - 1 : k, a = 1 << b2;
    if (mx <= mk + 3 * a) return w.ns(mx - mk, sub - mk);
    if (sub >= mk + a) {
      w.u(1, 1);
      i++;
      mk += a;
    } else {
      w.u(1, 0);
      return w.u(b2, sub - mk);
    }
  }
}
var DEFAULT_GM = () => Array.from({ length: 7 }, () => [0, 0, 1 << 16, 0, 0, 1 << 16]);
function writeFrameHeader(pp, env) {
  const w = new BitWriter(), seq = env.seq;
  const ft = pp.frameType, intra = ft === KEY || ft === INTRA_ONLY;
  const ohBits = seq.enableOrderHint ? seq.orderHintBits : 0;
  w.u(1, 0);
  w.u(2, ft);
  w.u(1, env.show ? 1 : 0);
  if (!env.show) w.u(1, env.showable ? 1 : 0);
  const errorRes = ft === SWITCH || ft === KEY && env.show ? true : pp.errorRes;
  if (!(ft === SWITCH || ft === KEY && env.show)) w.u(1, errorRes ? 1 : 0);
  w.u(1, pp.disableCdfUpdate ? 1 : 0);
  w.u(1, pp.screenContent ? 1 : 0);
  const forceIntegerMv = intra ? true : pp.screenContent ? pp.forceIntegerMv : false;
  if (pp.screenContent) w.u(1, pp.forceIntegerMv ? 1 : 0);
  const override = ft === SWITCH || pp.width !== seq.maxWidth || pp.height !== seq.maxHeight;
  if (ft !== SWITCH) w.u(1, override ? 1 : 0);
  if (ohBits) w.u(ohBits, pp.orderHint);
  const primary = intra || errorRes ? NONE : pp.primaryRefFrame;
  if (!(intra || errorRes)) w.u(3, primary);
  const refresh = ft === SWITCH || ft === KEY && env.show ? 255 : env.refresh;
  if (!(ft === SWITCH || ft === KEY && env.show)) w.u(8, refresh);
  if ((!intra || refresh !== 255) && errorRes && seq.enableOrderHint) for (let i = 0; i < 8; i++) w.u(ohBits, env.slots[i]?.orderHint ?? 0);
  const upscaledWidth = pp.width;
  const frameWidth = pp.superres ? Math.floor((upscaledWidth * 8 + (pp.superresDenom >> 1)) / pp.superresDenom) : upscaledWidth;
  const frameSize = () => {
    if (override) {
      w.u(16, pp.width - 1);
      w.u(16, pp.height - 1);
    }
    w.u(1, pp.superres ? 1 : 0);
    if (pp.superres) w.u(3, pp.superresDenom - 9);
    w.u(1, 0);
  };
  let hpMv = false;
  if (intra) {
    frameSize();
    if (pp.screenContent && upscaledWidth === frameWidth) w.u(1, pp.intrabc ? 1 : 0);
  } else {
    if (seq.enableOrderHint) w.u(1, 0);
    for (let i = 0; i < 7; i++) w.u(3, env.refIdx[i]);
    if (override && !errorRes) for (let i = 0; i < 7; i++) w.u(1, 0);
    frameSize();
    if (!forceIntegerMv) {
      hpMv = pp.hpMv;
      w.u(1, hpMv ? 1 : 0);
    }
    w.u(1, pp.interpFilter === 4 ? 1 : 0);
    if (pp.interpFilter !== 4) w.u(2, pp.interpFilter);
    w.u(1, pp.motionSwitchable ? 1 : 0);
    if (!errorRes && seq.enableOrderHint) w.u(1, pp.refFrameMvs ? 1 : 0);
  }
  if (!pp.disableCdfUpdate) w.u(1, pp.disableFrameEndUpdateCdf ? 1 : 0);
  const intrabc = intra && pp.screenContent && upscaledWidth === frameWidth && pp.intrabc;
  const miCols = 2 * (frameWidth + 7 >> 3), miRows = 2 * (pp.height + 7 >> 3);
  const sbShift = seq.sb128 ? 5 : 4, sbSize = sbShift + 2;
  const sbCols = seq.sb128 ? miCols + 31 >> 5 : miCols + 15 >> 4, sbRows = seq.sb128 ? miRows + 31 >> 5 : miRows + 15 >> 4;
  const maxTileWidthSb = 4096 >> sbSize, maxTileAreaSbAll = 4096 * 2304 >> 2 * sbSize;
  const minLog2TileCols = tileLog2(maxTileWidthSb, sbCols), maxLog2TileCols = tileLog2(1, Math.min(sbCols, 64)), maxLog2TileRows = tileLog2(1, Math.min(sbRows, 64));
  const minLog2Tiles = Math.max(minLog2TileCols, tileLog2(maxTileAreaSbAll, sbRows * sbCols));
  w.u(1, pp.uniformTiles ? 1 : 0);
  let colsLog2, rowsLog2;
  if (pp.uniformTiles) {
    const count = (sb, k) => {
      const t = sb + (1 << k) - 1 >> k;
      return Math.ceil(sb / t);
    };
    const pick = (min, max, sb, want, what) => {
      for (let k = min; k <= max; k++) if (count(sb, k) === want) return k;
      throw new Error(`${want} uniform tile ${what} do not fit ${sb} superblocks`);
    };
    colsLog2 = pick(minLog2TileCols, maxLog2TileCols, sbCols, pp.tileCols, "columns");
    for (let k = minLog2TileCols; k < maxLog2TileCols; k++) {
      w.u(1, k < colsLog2 ? 1 : 0);
      if (k >= colsLog2) break;
    }
    const minLog2TileRows = Math.max(minLog2Tiles - colsLog2, 0);
    rowsLog2 = pick(minLog2TileRows, maxLog2TileRows, sbRows, pp.tileRows, "rows");
    for (let k = minLog2TileRows; k < maxLog2TileRows; k++) {
      w.u(1, k < rowsLog2 ? 1 : 0);
      if (k >= rowsLog2) break;
    }
  } else {
    let widest = 0, start = 0;
    for (let i = 0; i < pp.tileCols; i++) {
      const size = pp.widthSbs[i];
      w.ns(Math.min(sbCols - start, maxTileWidthSb), size - 1);
      widest = Math.max(widest, size);
      start += size;
    }
    if (start !== sbCols) throw new Error(`tile columns of ${start} superblocks in a frame of ${sbCols}`);
    colsLog2 = tileLog2(1, pp.tileCols);
    const maxTileAreaSb = minLog2Tiles > 0 ? sbRows * sbCols >> minLog2Tiles + 1 : sbRows * sbCols;
    const maxTileHeightSb = Math.max(Math.floor(maxTileAreaSb / widest), 1);
    start = 0;
    for (let i = 0; i < pp.tileRows; i++) {
      const size = pp.heightSbs[i];
      w.ns(Math.min(sbRows - start, maxTileHeightSb), size - 1);
      start += size;
    }
    if (start !== sbRows) throw new Error(`tile rows of ${start} superblocks in a frame of ${sbRows}`);
    rowsLog2 = tileLog2(1, pp.tileRows);
  }
  if (colsLog2 > 0 || rowsLog2 > 0) {
    w.u(rowsLog2 + colsLog2, pp.contextUpdateTileId);
    w.u(2, 3);
  }
  const deltaQ = (v) => {
    w.u(1, v ? 1 : 0);
    if (v) w.su(7, v);
  };
  w.u(8, pp.baseQ);
  deltaQ(pp.dq.ydc);
  const diffUv = pp.dq.udc !== pp.dq.vdc || pp.dq.uac !== pp.dq.vac;
  w.u(1, diffUv ? 1 : 0);
  deltaQ(pp.dq.udc);
  deltaQ(pp.dq.uac);
  if (diffUv) {
    deltaQ(pp.dq.vdc);
    deltaQ(pp.dq.vac);
  }
  w.u(1, pp.qm.using ? 1 : 0);
  if (pp.qm.using) {
    w.u(4, pp.qm.y);
    w.u(4, pp.qm.u);
    w.u(4, pp.qm.v);
  }
  const SEG_BITS = [8, 6, 6, 6, 6, 3, 0, 0], SEG_SIGNED = [1, 1, 1, 1, 1, 0, 0, 0], SEG_MAX = [255, 63, 63, 63, 63, 7, 0, 0];
  w.u(1, pp.seg.enabled ? 1 : 0);
  if (pp.seg.enabled) {
    let updateData = true;
    if (primary !== NONE) {
      w.u(1, pp.seg.updateMap ? 1 : 0);
      if (pp.seg.updateMap) w.u(1, pp.seg.temporalUpdate ? 1 : 0);
      w.u(1, pp.seg.updateData ? 1 : 0);
      updateData = pp.seg.updateData;
    }
    if (updateData)
      for (let i = 0; i < 8; i++)
        for (let j = 0; j < 8; j++) {
          const en = pp.seg.mask[i] >> j & 1;
          w.u(1, en);
          if (!en || !SEG_BITS[j]) continue;
          const v = Math.max(SEG_SIGNED[j] ? -SEG_MAX[j] : 0, Math.min(SEG_MAX[j], pp.seg.data[i][j]));
          if (SEG_SIGNED[j]) w.su(1 + SEG_BITS[j], v);
          else w.u(SEG_BITS[j], v);
        }
  }
  if (pp.baseQ > 0) {
    w.u(1, pp.deltaQPresent ? 1 : 0);
    if (pp.deltaQPresent) w.u(2, pp.deltaQRes);
  }
  if (pp.baseQ > 0 && pp.deltaQPresent) {
    if (!intrabc) {
      w.u(1, pp.deltaLfPresent ? 1 : 0);
      if (pp.deltaLfPresent) {
        w.u(2, pp.deltaLfRes);
        w.u(1, pp.deltaLfMulti ? 1 : 0);
      }
    }
  }
  let codedLossless = true;
  for (let s = 0; s < 8; s++) {
    let q = pp.baseQ;
    if (pp.seg.enabled && pp.seg.mask[s] & 1) q = Math.max(0, Math.min(255, q + pp.seg.data[s][0]));
    if (!(q === 0 && !pp.dq.ydc && !pp.dq.uac && !pp.dq.udc && !pp.dq.vac && !pp.dq.vdc)) codedLossless = false;
  }
  const allLossless = codedLossless && frameWidth === upscaledWidth;
  if (!codedLossless && !intrabc) {
    w.u(6, pp.lfLevel[0]);
    w.u(6, pp.lfLevel[1]);
    if (pp.lfLevel[0] || pp.lfLevel[1]) {
      w.u(6, pp.lfLevel[2]);
      w.u(6, pp.lfLevel[3]);
    }
    w.u(3, pp.sharpness);
    w.u(1, pp.deltaEnabled ? 1 : 0);
    if (pp.deltaEnabled) {
      w.u(1, pp.deltaUpdate ? 1 : 0);
      if (pp.deltaUpdate) {
        for (let i = 0; i < 8; i++) w.u(1, 1), w.su(7, pp.refDeltas[i]);
        for (let i = 0; i < 2; i++) w.u(1, 1), w.su(7, pp.modeDeltas[i]);
      }
    }
  }
  if (!codedLossless && !intrabc && seq.enableCdef) {
    w.u(2, pp.cdefDampingMinus3);
    w.u(2, pp.cdefBits);
    for (let i = 0; i < 1 << pp.cdefBits; i++) {
      w.u(4, pp.cdefY[i] >> 2);
      w.u(2, pp.cdefY[i] & 3);
      w.u(4, pp.cdefUv[i] >> 2);
      w.u(2, pp.cdefUv[i] & 3);
    }
  }
  if (!allLossless && !intrabc) {
    const CODED = [0, 2, 3, 1];
    let usesLr = false, usesChromaLr = false;
    for (let i = 0; i < 3; i++) {
      w.u(2, CODED[pp.lrType[i]]);
      if (pp.lrType[i]) usesLr = true, usesChromaLr ||= i > 0;
    }
    if (usesLr) {
      if (seq.sb128) {
        if (pp.lrUnitShift < 1) throw new Error("lr_unit_shift 0 with 128x128 superblocks");
        w.u(1, pp.lrUnitShift - 1);
      } else {
        w.u(1, pp.lrUnitShift ? 1 : 0);
        if (pp.lrUnitShift) w.u(1, pp.lrUnitShift - 1);
      }
      if (usesChromaLr) w.u(1, pp.lrUvShift);
    }
  }
  if (!codedLossless) w.u(1, pp.txMode === 2 ? 1 : 0);
  if (!intra) w.u(1, pp.referenceSelect ? 1 : 0);
  const rel = (a, b) => {
    if (!seq.enableOrderHint) return 0;
    const diff = a - b, m = 1 << ohBits - 1;
    return (diff & m - 1) - (diff & m);
  };
  let skipAllowed = false;
  if (!intra && pp.referenceSelect && seq.enableOrderHint) {
    let fwd = -1, bwd = -1, fwdHint = 0, bwdHint = 0;
    const hint = (i) => env.slots[env.refIdx[i]]?.orderHint ?? 0;
    for (let i = 0; i < 7; i++) {
      const h = hint(i);
      if (rel(h, pp.orderHint) < 0) {
        if (fwd < 0 || rel(h, fwdHint) > 0) fwd = i, fwdHint = h;
      } else if (rel(h, pp.orderHint) > 0) {
        if (bwd < 0 || rel(h, bwdHint) < 0) bwd = i, bwdHint = h;
      }
    }
    if (fwd < 0) skipAllowed = false;
    else if (bwd >= 0) skipAllowed = true;
    else {
      let second = -1, secondHint = 0;
      for (let i = 0; i < 7; i++) {
        const h = hint(i);
        if (rel(h, fwdHint) < 0 && (second < 0 || rel(h, secondHint) > 0)) second = i, secondHint = h;
      }
      skipAllowed = second >= 0;
    }
  }
  if (skipAllowed) w.u(1, pp.skipModePresent ? 1 : 0);
  if (!intra && !errorRes) w.u(1, pp.warpedMotion ? 1 : 0);
  w.u(1, pp.reducedTxSet ? 1 : 0);
  if (!intra) {
    const prev = primary === NONE ? DEFAULT_GM() : env.slots[env.refIdx[primary]]?.gm ?? DEFAULT_GM();
    for (let ref = 0; ref < 7; ref++) {
      const { type, mat } = pp.gm[ref];
      w.u(1, type !== IDENTITY ? 1 : 0);
      if (type !== IDENTITY) {
        w.u(1, type === ROTZOOM ? 1 : 0);
        if (type !== ROTZOOM) w.u(1, type === TRANSLATION ? 1 : 0);
      }
      const param = (idx) => {
        let absBits = 12, precBits = 15;
        if (idx < 2) {
          if (type === TRANSLATION) absBits = 9 - (hpMv ? 0 : 1), precBits = 3 - (hpMv ? 0 : 1);
          else absBits = 12, precBits = 6;
        }
        const precDiff = 16 - precBits, round = idx % 3 === 2 ? 1 << 16 : 0, sub = idx % 3 === 2 ? 1 << precBits : 0, mx = 1 << absBits;
        const r = (prev[ref][idx] >> precDiff) - sub, v = mat[idx] - round >> precDiff;
        if (v * 2 ** precDiff + round !== mat[idx]) throw new Error(`a global motion parameter ${mat[idx]} not on its ${precBits}-bit grid`);
        writeSignedSubexpWithRef(w, v, -mx, mx + 1, r);
      };
      if (type >= ROTZOOM) {
        param(2);
        param(3);
        if (type === AFFINE) param(4), param(5);
      }
      if (type >= TRANSLATION) param(0), param(1);
    }
  }
  if (seq.filmGrainPresent && (env.show || env.showable)) {
    const g = pp.grain;
    w.u(1, g.apply ? 1 : 0);
    if (g.apply) {
      w.u(16, g.seed);
      if (ft === INTER) w.u(1, 1);
      w.u(4, g.y.length);
      for (const [v, s] of g.y) w.u(8, v), w.u(8, s);
      w.u(1, g.chromaScalingFromLuma ? 1 : 0);
      const noChroma = g.chromaScalingFromLuma || pp.ssx === 1 && pp.ssy === 1 && g.y.length === 0;
      if (!noChroma) {
        w.u(4, g.cb.length);
        for (const [v, s] of g.cb) w.u(8, v), w.u(8, s);
        w.u(4, g.cr.length);
        for (const [v, s] of g.cr) w.u(8, v), w.u(8, s);
      }
      const numCb = noChroma ? 0 : g.cb.length, numCr = noChroma ? 0 : g.cr.length;
      w.u(2, g.scalingMinus8);
      w.u(2, g.arLag);
      const numPosLuma = 2 * g.arLag * (g.arLag + 1);
      const numPosChroma = g.y.length ? numPosLuma + 1 : numPosLuma;
      if (g.y.length) for (let i = 0; i < numPosLuma; i++) w.u(8, g.arY[i] + 128);
      if (g.chromaScalingFromLuma || numCb) for (let i = 0; i < numPosChroma; i++) w.u(8, g.arCb[i] + 128);
      if (g.chromaScalingFromLuma || numCr) for (let i = 0; i < numPosChroma; i++) w.u(8, g.arCr[i] + 128);
      w.u(2, g.arShiftMinus6);
      w.u(2, g.scaleShift);
      if (numCb) w.u(8, g.cbMult), w.u(8, g.cbLumaMult), w.u(9, g.cbOffset);
      if (numCr) w.u(8, g.crMult), w.u(8, g.crLumaMult), w.u(9, g.crOffset);
      w.u(1, g.overlap ? 1 : 0);
      w.u(1, g.clip ? 1 : 0);
    }
  }
  w.trailing();
  return { data: w.bytes(), tileBits: colsLog2 + rowsLog2, numTiles: pp.tileCols * pp.tileRows };
}
function writeTileGroup(tg, numTiles, tileBits, whole) {
  const w = new BitWriter();
  if (numTiles > 1) {
    w.u(1, whole ? 0 : 1);
    if (!whole) w.u(tileBits, tg.start), w.u(tileBits, tg.end);
  }
  w.align();
  for (const [i, t] of tg.tiles.entries()) {
    if (i < tg.tiles.length - 1) {
      const n = t.length - 1;
      w.bytes8(Uint8Array.of(n & 255, n >> 8 & 255, n >> 16 & 255, n >>> 24));
    }
    w.bytes8(t);
  }
  return w.bytes();
}
function showExistingHeader(idx) {
  const w = new BitWriter();
  w.u(1, 1);
  w.u(3, idx);
  w.trailing();
  return w.bytes();
}
var TD = obu(OBU_TEMPORAL_DELIMITER, new Uint8Array(0));
var cat = (parts) => {
  let n = 0;
  for (const p of parts) n += p.length;
  const out = new Uint8Array(n);
  n = 0;
  for (const p of parts) out.set(p, n), n += p.length;
  return out;
};
function av1Adapter(width, height, log, conservative = false) {
  let mode = conservative ? "conservative" : "model";
  let seq = null, seqKey = "";
  let seqObu = null;
  let slots = new Array(8).fill(null);
  let unstored = null;
  let redecodes = 0, hidden = 0, stored = 0;
  const warned = /* @__PURE__ */ new Set();
  const warn = (m) => {
    if (!warned.has(m)) warned.add(m), log?.(`[host] va: AV1: ${m}`);
  };
  void warn;
  return {
    config: () => seq ? { codec: av1CodecString(seq.level) } : null,
    mode: () => mode,
    conservative() {
      mode = "conservative";
      return false;
    },
    state: () => ({ slots: slots.map((s) => s?.pic ?? null), redecodes, hidden }),
    info: () => ({ redecodes, deferred: stored, hidden }),
    filler() {
      const i = slots.findIndex((s) => s && s.frameType !== KEY);
      return i < 0 ? null : { data: cat([TD, obu(OBU_FRAME_HEADER, showExistingHeader(i))]), key: false, output: false, added: true };
    },
    picture(p) {
      const pb = p.bufs.find((b) => b.type === VA_BUF.picture);
      if (!pb) throw new Error("no picture parameters");
      const pp = parseVaAv1PicParams(pb.data);
      if (pp.profile !== 0) throw new Error(`profile ${pp.profile} (only Main, profile 0, is supported)`);
      if (pp.bitDepthIdx !== 0) throw new Error(`a bit depth of ${[8, 10, 12][pp.bitDepthIdx] ?? "?"} (only 8 is supported)`);
      if (pp.mono) throw new Error("monochrome is not supported");
      if (pp.ssx !== 1 || pp.ssy !== 1) throw new Error("only 4:2:0 is supported");
      if (pp.largeScaleTile) throw new Error("large-scale tile is not supported");
      if (pp.frameType === KEY && !pp.showFrame) throw new Error("hidden key frames are not supported");
      if (!pp.tileCols || !pp.tileRows || pp.tileCols > 64 || pp.tileRows > 64) throw new Error(`a bad tile layout ${pp.tileCols}x${pp.tileRows}`);
      const groups = av1TileGroups(p, pp.tileCols);
      if (!groups.length) throw new Error("no tile data");
      const numTiles = pp.tileCols * pp.tileRows;
      if (groups[0].start !== 0 || groups[groups.length - 1].end !== numTiles - 1 || groups.some((g, i) => i && g.start !== groups[i - 1].end + 1))
        throw new Error(`tile groups that do not cover the ${numTiles} tiles`);
      const key = pp.frameType === KEY && pp.showFrame;
      const s = {
        stillPicture: pp.stillPicture,
        level: 0,
        maxWidth: Math.max(width, pp.width, seq?.maxWidth ?? 0),
        maxHeight: Math.max(height, pp.height, seq?.maxHeight ?? 0),
        sb128: pp.sb128,
        enableFilterIntra: pp.enableFilterIntra,
        enableIntraEdge: pp.enableIntraEdge,
        enableInterintra: pp.enableInterintra,
        enableMasked: pp.enableMasked,
        enableDualFilter: pp.enableDualFilter,
        enableOrderHint: pp.enableOrderHint,
        enableJntComp: pp.enableJntComp,
        orderHintBits: pp.orderHintBits,
        enableCdef: pp.enableCdef,
        colorRange: pp.colorRange,
        chromaSamplePosition: pp.chromaSamplePosition,
        filmGrainPresent: pp.filmGrainPresent
      };
      if (key) {
        s.maxWidth = Math.max(width, pp.width);
        s.maxHeight = Math.max(height, pp.height);
      }
      s.level = av1Level(s.maxWidth, s.maxHeight);
      const k = JSON.stringify(s);
      let reconfigure = false;
      if (k !== seqKey) {
        if (!key) {
          if (!seq) throw new Error("the stream does not start with a key frame");
          throw new Error("a new sequence header in an inter frame");
        }
        reconfigure = seq !== null && av1CodecString(seq.level) !== av1CodecString(s.level);
        seq = s;
        seqKey = k;
        seqObu = obu(OBU_SEQUENCE_HEADER, writeSequenceHeader(s));
      }
      const sq = seq;
      const chunks = [];
      const live = new Set(key ? [] : pp.refFrameMap.map((_, i) => p.refs[i] ?? 0).filter((x) => x > 0));
      const has = (pic) => slots.findIndex((x) => x?.pic === pic);
      const dead = () => slots.findIndex((x, i) => !x || !live.has(x.pic) || has(x.pic) !== i);
      if (key) {
        unstored = null;
      } else {
        if (unstored && live.has(unstored.pic) && has(unstored.pic) < 0) {
          const d2 = dead();
          if (d2 < 0) throw new Error("no decoder slot for a reference (the app's map holds 9 pictures?)");
          chunks.push({ data: unstored.chunk(1 << d2), key: false, output: false, added: true });
          slots[d2] = unstored.slot(1 << d2);
          redecodes++;
        }
        unstored = null;
        for (const pic of live) if (has(pic) < 0) throw new Error(`a reference (picture ${pic}) the decoder does not hold`);
      }
      const refIdx = pp.refFrameIdx.map((i) => {
        if (key || pp.frameType === INTRA_ONLY) return 0;
        const pic = p.refs[i] ?? 0, at = pic ? has(pic) : -1;
        if (at < 0) throw new Error(`ref_frame_idx names slot ${i}, which holds no picture the decoder has`);
        return at;
      });
      const d = key ? -1 : dead();
      const refresh = key ? 255 : d >= 0 ? 1 << d : 0;
      const intra = pp.frameType === KEY || pp.frameType === INTRA_ONLY;
      const ownGm = intra ? DEFAULT_GM() : pp.gm.map((g) => g.type === IDENTITY ? [0, 0, 1 << 16, 0, 0, 1 << 16] : g.mat.slice());
      const slotOf = () => ({ pic: p.pic, orderHint: pp.orderHint, frameType: pp.frameType, gm: ownGm });
      const before = slots.slice();
      const header = (show, showable, r) => writeFrameHeader(pp, { seq: sq, show, showable, refresh: r, refIdx, slots: before });
      const tus = (show, showable, r, withSeq) => {
        const h = header(show, showable, r);
        const parts = [TD, ...withSeq ? [seqObu] : [], obu(OBU_FRAME_HEADER, h.data)];
        for (const g of groups) parts.push(obu(OBU_TILE_GROUP, writeTileGroup(g, h.numTiles, h.tileBits, groups.length === 1)));
        return cat(parts);
      };
      if (!pp.showFrame) hidden++;
      const chunk = { data: tus(true, false, refresh, key), key, output: true, ...reconfigure ? { reconfigure } : {} };
      if (key) slots = new Array(8).fill(null).map(() => slotOf());
      else if (d >= 0) slots[d] = slotOf();
      else {
        const notStored = () => {
          unstored = { pic: p.pic, slot: slotOf, chunk: (r) => tus(false, true, r, false) };
          return { ...chunk, data: tus(true, false, 0, false) };
        };
        chunk.hold = (next) => {
          if (!next) return notStored();
          const kept = new Set(pp.refFrameMap.map((_, i) => next.refs[i] ?? 0).filter((x) => x > 0));
          if (!kept.has(p.pic)) return { ...chunk, data: tus(true, false, 0, false) };
          const free = slots.findIndex((x, i) => !x || !kept.has(x.pic) || has(x.pic) !== i);
          if (free < 0) return notStored();
          stored++;
          slots[free] = slotOf();
          return { ...chunk, data: tus(true, false, 1 << free, false) };
        };
      }
      chunks.push(chunk);
      return chunks;
    }
  };
}

// src/va-enc.ts
var VA_ENC_BUF = { coded: 21, sequence: 22, picture: 23, slice: 24, packedHeaderParameter: 25, packedHeaderData: 26, misc: 27 };
var VA_MISC = { frameRate: 0, rateControl: 1, maxFrameSize: 4, hrd: 5, qualityLevel: 6 };
var BITRATE_MODE = { cbr: "constant", vbr: "variable", cqp: "quantizer" };
var CHUNK_MAX = 63 << 20;
var KEPT_MAX = 256 << 20;
var STALL = [100, 2e3, 1e3];
var RECOVER_MAX = 2;
var GUEST_COLOUR = { primaries: "smpte170m", transfer: "smpte170m", matrix: "smpte170m", fullRange: false };
var CAMERA_WHY = /* @__PURE__ */ new Set(["off", "query", "not dequeued", "writable", "no id", "layout"]);
var CLOSED_KEPT = 8;
function vp9Level(w, h) {
  const s = w * h;
  for (const [max, level] of [[36864, 10], [73728, 11], [122880, 20], [245760, 21], [552960, 30], [983040, 31], [2228224, 40], [8912896, 50], [35651584, 60]]) if (s <= max) return level;
  return 62;
}
var VP9_QINDEX = [0, 4, 8, 12, 16, 20, 24, 28, 32, 36, 40, 44, 48, 52, 56, 60, 64, 68, 72, 76, 80, 84, 88, 92, 96, 100, 104, 108, 112, 116, 120, 124, 128, 132, 136, 140, 144, 148, 152, 156, 160, 164, 168, 172, 176, 180, 184, 188, 192, 196, 200, 204, 208, 212, 216, 220, 224, 228, 232, 236, 240, 244, 249, 255];
function vp9Quantizer(qindex) {
  let best = 0;
  for (let q = 1; q < 64; q++) if (Math.abs(VP9_QINDEX[q] - qindex) < Math.abs(VP9_QINDEX[best] - qindex)) best = q;
  return best;
}
var u32 = (b, off) => new DataView(b.data.buffer, b.data.byteOffset, b.data.byteLength).getUint32(off, true);
function vp9Encoder() {
  return {
    config: (w, h) => ({ codec: `vp09.00.${vp9Level(w, h)}.08` }),
    picture(p) {
      let seq, pic;
      for (const b of p.bufs) {
        if (b.type === VA_ENC_BUF.sequence && b.num) seq = b;
        else if (b.type === VA_ENC_BUF.picture && b.num) pic = b;
      }
      if (!pic) throw new Error("no picture parameters");
      if (pic.size < 100) throw new Error(`picture parameters of ${pic.size} bytes (at least 100)`);
      if (seq && seq.size < 28) throw new Error(`sequence parameters of ${seq.size} bytes (at least 28)`);
      const srcWidth = u32(pic, 0), srcHeight = u32(pic, 4);
      let width = u32(pic, 8), height = u32(pic, 12);
      if (!width || !height) width = srcWidth, height = srcHeight;
      for (const v of [srcWidth, srcHeight, width, height]) if (!(v >= 1 && v <= 16384)) throw new Error(`a frame of ${srcWidth}x${srcHeight} encoded as ${width}x${height}`);
      const refFlags = u32(pic, 56), picFlags = u32(pic, 60);
      return {
        width,
        height,
        srcWidth,
        srcHeight,
        key: (picFlags & 1) === 0 || (refFlags & 1) === 1,
        show: (picFlags & 2) !== 0,
        qindex: pic.data[65],
        bitrate: seq ? u32(seq, 20) : 0,
        intraPeriod: seq ? u32(seq, 24) : 0
      };
    },
    options: (params, mode) => mode === "cqp" && params.qindex !== null ? { vp9: { quantizer: vp9Quantizer(params.qindex) } } : {}
  };
}
var ENCODERS = [
  { profile: "vp9.0", label: "VP9 profile 0", probe: (w, h) => `vp09.00.${vp9Level(w, h)}.08`, create: vp9Encoder }
];
function encWebCodecs() {
  const g = globalThis;
  return g.VideoEncoder && g.VideoFrame ? g : void 0;
}
async function probeEncoders(wc, hw) {
  const out = { profiles: [], modes: {}, support: {} };
  if (!wc) return out;
  const ask = (k, bitrateMode, acc) => wc.VideoEncoder.isConfigSupported({ codec: k.probe(1920, 1080), width: 1920, height: 1080, bitrate: 4e6, bitrateMode, framerate: 30, latencyMode: "realtime", hardwareAcceleration: acc }).then((s) => !!s.supported, () => false);
  await Promise.all(ENCODERS.map(async (k) => {
    const [cbr, vbr, cqp, hard, soft] = await Promise.all([ask(k, "constant", hw), ask(k, "variable", hw), ask(k, "quantizer", hw), ask(k, "variable", "prefer-hardware"), ask(k, "variable", "prefer-software")]);
    out.support[k.profile] = { hardware: hard, software: soft };
    const modes = [];
    if (cqp) modes.push("cqp");
    if (cbr) modes.push("cbr");
    if (vbr) modes.push("vbr");
    if (!modes.length) return;
    out.modes[k.profile] = modes;
    out.profiles.push(k.profile);
  }));
  out.profiles.sort((a, b) => ENCODERS.findIndex((k) => k.profile === a) - ENCODERS.findIndex((k) => k.profile === b));
  return out;
}
function encodeStats() {
  return {
    contexts: 0,
    opened: 0,
    encoders: 0,
    pictures: 0,
    chunks: 0,
    keyFrames: 0,
    codedBytes: 0,
    uploads: 0,
    uploadBytes: 0,
    kept: 0,
    decoded: 0,
    black: 0,
    keptBytes: 0,
    camera: 0,
    cameraFrames: 0,
    cameraFallbacks: {},
    frameMs: 0,
    failed: 0,
    errors: 0,
    reclaims: 0,
    flushes: 0,
    recoveries: 0,
    reconfigures: 0,
    fallbacks: 0,
    hidden: 0,
    list: []
  };
}
var now = () => globalThis.performance?.now() ?? Date.now();
var errText = (e) => e?.message ?? String(e);
var VaEncoders = class {
  #h;
  #ctxs = /* @__PURE__ */ new Map();
  /** surface id -> the pixels of its last upload, kept for an encode of it unchanged */
  #kept = /* @__PURE__ */ new Map();
  #keptBytes = 0;
  #warned = /* @__PURE__ */ new Set();
  #black = /* @__PURE__ */ new Map();
  #closed = false;
  #injections = [];
  constructor(h) {
    this.#h = h;
  }
  has(id) {
    return this.#ctxs.has(id);
  }
  #once(key, msg) {
    if (this.#warned.has(key)) return;
    this.#warned.add(key);
    this.#h.log(msg);
  }
  /** `ctx` with `entry: "enc"`: an encode context (its encoder is made at its first picture, whose size it takes). */
  async ctx(m) {
    const kind = ENCODERS.find((k) => k.profile === m.profile);
    const sup = await this.#h.support();
    if (!kind || !sup.profiles.includes(kind.profile)) return { err: `profile ${m.profile} has no encoder here` };
    const w = Number(m.width), h = Number(m.height);
    if (!(Number.isInteger(w) && Number.isInteger(h) && w > 0 && h > 0 && w <= 16384 && h <= 16384)) return { err: `a bad size ${m.width}x${m.height}` };
    const modes = sup.modes[kind.profile] ?? [];
    const mode = modes.includes(m.rc) ? m.rc : modes[0];
    const base = this.#h.hardwareAcceleration;
    const ladder = base === "prefer-software" ? [base] : [base, "prefer-software"];
    const ok = [];
    for (const acc of ladder) {
      const cfg = { codec: kind.probe(w, h), width: w, height: h, bitrate: 2e6, bitrateMode: BITRATE_MODE[mode], framerate: 30, latencyMode: "realtime", hardwareAcceleration: acc };
      if ((await this.#h.wc.VideoEncoder.isConfigSupported(cfg).catch(() => ({ supported: false }))).supported) ok.push(acc);
    }
    if (!ok.length) return { err: `VideoEncoder.isConfigSupported(${kind.probe(w, h)}, ${w}x${h}, ${BITRATE_MODE[mode]}) said no` };
    const info = {
      id: Number(m.id),
      profile: kind.profile,
      width: w,
      height: h,
      frameWidth: 0,
      frameHeight: 0,
      codec: null,
      rc: mode,
      bitrate: 0,
      framerate: 30,
      hardwareAcceleration: ok[0],
      open: true,
      pictures: 0,
      chunks: 0,
      keyFrames: 0,
      bytes: 0,
      failed: 0,
      recoveries: 0,
      reconfigures: 0,
      latencyMs: 0
    };
    const c = {
      id: Number(m.id),
      kind,
      adapter: kind.create(),
      width: w,
      height: h,
      mode,
      bitrate: 0,
      framerate: 30,
      encoder: null,
      configKey: "",
      frameW: 0,
      frameH: 0,
      ladder: ok,
      rung: 0,
      everOutput: false,
      queue: [],
      inflight: /* @__PURE__ */ new Map(),
      seq: 0,
      tsNext: 0,
      needKey: true,
      fails: 0,
      timer: null,
      flushing: null,
      flushSeq: 0,
      latency: 0,
      closing: false,
      info
    };
    const old = this.#ctxs.get(c.id);
    if (old) this.#drop(old, "its context was replaced");
    this.#ctxs.set(c.id, c);
    this.#h.open.add(info);
    this.#h.stats.contexts++;
    this.#h.stats.opened++;
    return {};
  }
  /** `ctx_free` of an encode context (false: not one): what it submitted still completes, then the encoder is closed. */
  free(id) {
    const c = this.#ctxs.get(id);
    if (!c) return false;
    this.#ctxs.delete(id);
    c.closing = true;
    this.#retire(c);
    return true;
  }
  /** `surf_free`: kept pixels of these surfaces go. */
  surfFree(ids) {
    for (const id of ids) this.#unkeep(id);
  }
  #unkeep(id) {
    const k = this.#kept.get(id);
    if (!k) return;
    this.#kept.delete(id);
    this.#keptBytes -= k.data.length;
    this.#h.stats.keptBytes = this.#keptBytes;
  }
  /** The stream ended: encoders closed, frames closed, nothing more sent. */
  close() {
    this.#closed = true;
    for (const c of this.#ctxs.values()) this.#drop(c, "the link closed");
    this.#ctxs.clear();
    this.#kept.clear();
    this.#keptBytes = 0;
    this.#h.stats.keptBytes = 0;
  }
  /**
   * `enc`: one VA encode picture (its buffers, then its input's pixels when
   * sent). One naming a camera frame (`src.camera`) that the host does not
   * have returns why, and nothing else happens: the driver sends the
   * pixels instead (with the same picture id).
   */
  enc(m, bin) {
    const st = this.#h.stats;
    const pic = Number(m.pic), surface = Number(m.surface);
    if (!(pic > 0) || !Number.isSafeInteger(pic)) throw new Error(`a bad picture id ${m.pic}`);
    const c = this.#ctxs.get(Number(m.ctx));
    const src = m.src && typeof m.src === "object" ? m.src : {};
    let cam = null;
    if (src.camera !== void 0 && c && !c.closing) {
      const r = this.#camera(src.camera);
      if (typeof r === "string") {
        st.cameraFallbacks[r] = (st.cameraFallbacks[r] ?? 0) + 1;
        return r;
      }
      cam = r;
    }
    st.pictures++;
    const fail = (why2) => {
      st.failed++;
      if (c) c.info.failed++;
      if (cam?.kind === "frame") cam.frame.close();
      this.#notice({ ev: "coded", pic, err: why2 });
      return void 0;
    };
    if (!c || c.closing) return fail(`no encode context ${m.ctx}`);
    c.info.pictures++;
    const bufs = [];
    let off = 0;
    for (const b of Array.isArray(m.bufs) ? m.bufs : []) {
      const [type, size, num] = (Array.isArray(b) ? b : []).map(Number);
      const len = size * num;
      if (!Number.isSafeInteger(size) || !Number.isSafeInteger(num) || size < 0 || num < 0 || !Number.isSafeInteger(len) || off + len > bin.length) throw new Error(`buffers beyond the frame's ${bin.length} bytes`);
      bufs.push({ type, size, num, data: bin.subarray(off, off + len) });
      off += len;
    }
    const vp = { pic, surface, profile: c.kind.profile, width: c.width, height: c.height, bufs, refs: [] };
    let params;
    try {
      params = c.adapter.picture(vp);
    } catch (e) {
      return fail(`${c.kind.label}: ${errText(e)}`);
    }
    if (!params.show) {
      st.hidden++;
      this.#once("hidden", `[host] va: ${c.kind.label} encode: the app asks for hidden frames (show_frame 0), which WebCodecs does not make: encoded shown (the stream stays valid; a player shows them)`);
    }
    const job = { pic, surface, params, input: null, ready: false, failed: null, kept: false, rc: this.#misc(bufs, params), ts: 0, seq: 0, t0: now() };
    try {
      if (cam) {
        job.input = cam;
        job.ready = true;
        cam = null;
        st.camera++;
      } else if (src.pixels) {
        if (typeof src.why === "string" && src.why !== "host") {
          const why2 = CAMERA_WHY.has(src.why) ? src.why : "other";
          st.cameraFallbacks[why2] = (st.cameraFallbacks[why2] ?? 0) + 1;
        }
        const p = src.pixels, w = Number(p.width), hh = Number(p.height), pitch = Number(p.pitch), gen = Number(p.gen);
        if (!(Number.isInteger(w) && Number.isInteger(hh) && Number.isInteger(pitch) && w > 0 && hh > 0 && w <= 16384 && hh <= 16384 && pitch >= w && pitch <= 65536)) throw new Error(`pixels of a bad layout (${p.width}x${p.height}, pitch ${p.pitch})`);
        const n = pitch * hh + pitch * (hh + 1 >> 1);
        if (off + n > bin.length) throw new Error(`pixels of ${n} bytes, ${bin.length - off} sent`);
        const data = bin.subarray(off, off + n);
        job.input = { kind: "nv12", data, pitch, uv: pitch * hh, width: w, height: hh };
        job.ready = true;
        st.uploads++;
        st.uploadBytes += n;
        this.#unkeep(surface);
        if (Number.isSafeInteger(gen) && gen > 0 && this.#keptBytes + n <= KEPT_MAX) {
          this.#kept.set(surface, { gen, data, pitch, width: w, height: hh });
          this.#keptBytes += n;
          st.keptBytes = this.#keptBytes;
          job.kept = true;
        }
      } else if (src.kept !== void 0) {
        const k = this.#kept.get(surface);
        if (!k || k.gen !== Number(src.kept)) throw new Error(`no kept pixels of surface ${surface} (generation ${src.kept})`);
        job.input = { kind: "nv12", data: k.data, pitch: k.pitch, uv: k.pitch * k.height, width: k.width, height: k.height };
        job.ready = true;
        job.kept = true;
        st.kept++;
      } else if (src.pic !== void 0) {
        st.decoded++;
        const id = Number(src.pic);
        this.#h.source(id, surface, (s) => this.#resolved(c, job, s));
      } else {
        st.black++;
        job.input = this.#blackInput(params.srcWidth, params.srcHeight);
        job.ready = true;
      }
    } catch (e) {
      return fail(errText(e));
    }
    c.queue.push(job);
    const due = this.#due();
    this.#pump(c);
    for (const what of due) this.#inject(c, what);
  }
  /**
   * `src.camera` ({id, width, height}): the camera frame the store has by
   * that id, NV12 of that size, as an input: the camera's VideoFrame
   * (cloned) where the store holds it and its colour space is the one the
   * guest's pixels get (so the stream is what the pixels would have made),
   * else the store's copy of the pixels (no copy here); or why not.
   */
  #camera(sc) {
    if (!this.#h.camera) return "not kept here";
    const w = Number(sc?.width), h = Number(sc?.height);
    if (!(Number.isInteger(w) && Number.isInteger(h) && w > 0 && h > 0 && w <= 16384 && h <= 16384)) return "size";
    const e = this.#h.camera(sc?.id, w, h);
    if (typeof e === "string") return e;
    if (e.data.length !== w * h + w * (h + 1 >> 1)) return "size";
    const vf = e.frame, cs = vf?.colorSpace, vr = vf?.visibleRect;
    if (vf && cs && cs.matrix === GUEST_COLOUR.matrix && cs.primaries === GUEST_COLOUR.primaries && cs.transfer === GUEST_COLOUR.transfer && cs.fullRange === false && (!vr || vr.width === w && vr.height === h)) {
      try {
        const frame = vf.clone();
        this.#h.stats.cameraFrames++;
        return { kind: "frame", frame, width: w, height: h };
      } catch {
      }
    }
    return { kind: "nv12", data: e.data, pitch: w, uv: w * h, width: w, height: h };
  }
  /** The misc parameter buffers (VAEncMiscParameterBuffer: a u32 type, then its struct): rate control, frame rate. */
  #misc(bufs, params) {
    const rc = {};
    if (params.bitrate > 0) rc.bitrate = params.bitrate;
    for (const b of bufs) {
      if (b.type !== VA_ENC_BUF.misc || b.size < 8) continue;
      for (let i = 0; i < b.num; i++) {
        const e = b.data.subarray(i * b.size, (i + 1) * b.size);
        const dv = new DataView(e.buffer, e.byteOffset, e.byteLength), type = dv.getUint32(0, true);
        if (type === VA_MISC.rateControl && e.length >= 12) {
          const bps = dv.getUint32(4, true), pct = dv.getUint32(8, true);
          if (bps > 0) rc.bitrate = Math.round(bps * (pct > 0 && pct <= 100 ? pct : 100) / 100);
        } else if (type === VA_MISC.frameRate) {
          const fr = dv.getUint32(4, true), num = fr & 65535, den = fr >>> 16 || 1;
          if (num > 0 && num / den <= 1e3) rc.framerate = num / den;
        }
      }
    }
    return rc;
  }
  #blackInput(w, h) {
    const pitch = w + 63 & ~63, key = `${w}x${h}`;
    let data = this.#black.get(key);
    if (!data) {
      data = new Uint8Array(pitch * h + pitch * (h + 1 >> 1));
      data.fill(16, 0, pitch * h);
      data.fill(128, pitch * h);
      this.#black.set(key, data);
    }
    return { kind: "nv12", data, pitch, uv: pitch * h, width: w, height: h };
  }
  /** A decoded picture came for a job: its frame cloned (owned), or its NV12. */
  #resolved(c, job, s) {
    if (job.ready || job.failed) return;
    if (this.#closed) return;
    try {
      if (!s) job.failed = "no decoded picture of that surface to encode";
      else if (s.frame) job.input = { kind: "frame", frame: new this.#h.wc.VideoFrame(s.frame, { timestamp: 0 }), width: s.width, height: s.height };
      else if (s.data) {
        const pitch = s.width + 63 & ~63;
        job.input = { kind: "nv12", data: s.data, pitch, uv: pitch * s.height, width: s.width, height: s.height, colorSpace: s.colorSpace ?? null };
      } else job.failed = "the decoded picture has no pixels left";
      if (s?.failed) this.#once("srcfailed", `[host] va: an encode's input picture failed to decode (${s.failed}): its stand-in is encoded`);
    } catch (e) {
      job.failed = `its decoded picture: ${errText(e)}`;
    }
    job.ready = true;
    this.#pump(c);
  }
  /** Jobs to the encoder in order, as far as their inputs are known. */
  #pump(c) {
    while (!this.#closed && c.queue.length && c.queue[0].ready) this.#submit(c, c.queue.shift());
    if (c.closing && !c.queue.length) this.#retire(c);
  }
  #config(c, w, h) {
    const cfg = {
      ...c.adapter.config(w, h),
      width: w,
      height: h,
      framerate: c.framerate,
      latencyMode: "realtime",
      bitrateMode: BITRATE_MODE[c.mode],
      hardwareAcceleration: c.ladder[c.rung]
    };
    if (c.mode !== "cqp") cfg.bitrate = c.bitrate > 0 ? c.bitrate : Math.max(1e5, Math.round(w * h * c.framerate * 0.1));
    return cfg;
  }
  #makeEncoder(c) {
    const enc = new this.#h.wc.VideoEncoder({
      output: (chunk) => this.#output(c, enc, chunk),
      error: (e) => this.#failed(c, enc, e)
    });
    c.encoder = enc;
    this.#h.stats.encoders++;
    c.configKey = "";
    c.needKey = true;
    return enc;
  }
  #closeEncoder(c) {
    const enc = c.encoder;
    if (!enc) return;
    c.encoder = null;
    this.#h.stats.encoders--;
    if (enc.state !== "closed") {
      try {
        enc.close();
      } catch {
      }
    }
  }
  /** One picture to the encoder: configured (again) as its size and rate control say, a key frame where asked or needed. */
  #submit(c, job) {
    if (job.failed) return this.#fail(c, job, job.failed);
    if (c.encoder && c.encoder.state === "closed") {
      c.queue.unshift(job);
      return this.#failed(c, c.encoder, Object.assign(new Error("the encoder was closed"), { name: "QuotaExceededError" }));
    }
    let frame = null;
    try {
      if (job.rc.mode) c.mode = job.rc.mode;
      if (job.rc.bitrate) c.bitrate = job.rc.bitrate;
      if (job.rc.framerate) c.framerate = job.rc.framerate;
      const { width: w, height: h } = job.params;
      if (!c.encoder) this.#makeEncoder(c);
      const cfg = this.#config(c, w, h), key = JSON.stringify(cfg);
      if (key !== c.configKey) {
        if (c.configKey) {
          this.#h.stats.reconfigures++;
          c.info.reconfigures++;
        }
        if (w !== c.frameW || h !== c.frameH) c.needKey = true;
        c.encoder.configure(cfg);
        c.configKey = key;
        c.frameW = w;
        c.frameH = h;
        Object.assign(c.info, { codec: cfg.codec, rc: c.mode, bitrate: cfg.bitrate ?? 0, framerate: c.framerate, frameWidth: w, frameHeight: h, hardwareAcceleration: c.ladder[c.rung] });
      }
      const dur = Math.round(1e6 / c.framerate);
      job.seq = ++c.seq;
      job.ts = c.tsNext;
      c.tsNext += dur;
      const tf = now();
      frame = this.#frame(job, dur);
      this.#h.stats.frameMs += now() - tf;
      const keyFrame = job.params.key || c.needKey;
      c.needKey = false;
      c.inflight.set(job.ts, job);
      c.encoder.encode(frame, { keyFrame, ...c.adapter.options(job.params, c.mode) });
      this.#progress(c);
    } catch (e) {
      c.inflight.delete(job.ts);
      this.#h.stats.errors++;
      if (!c.everOutput && c.rung + 1 < c.ladder.length) this.#fallback(c, e);
      else if (c.fails >= RECOVER_MAX) {
        this.#fail(c, job, `VideoEncoder: ${errText(e)}`);
        return this.#recover(c, errText(e));
      }
      c.queue.unshift(job);
      this.#recover(c, errText(e));
    } finally {
      try {
        frame?.close();
      } catch {
      }
    }
  }
  /** The frame the encoder gets (closed after encode(), which clones it): the input's source part, top left, with the picture's timestamp. */
  #frame(job, dur) {
    const inp = job.input, VF = this.#h.wc.VideoFrame;
    const sw = job.params.srcWidth, sh = job.params.srcHeight;
    const vw = Math.min(sw, inp.width), vh = Math.min(sh, inp.height);
    if (vw < sw || vh < sh) this.#once("small", `[host] va: an encode's input (${inp.width}x${inp.height}) is smaller than the source it names (${sw}x${sh}): the encoder scales it`);
    if (inp.kind === "frame") {
      const r = inp.frame.visibleRect ?? { x: 0, y: 0, width: inp.frame.displayWidth, height: inp.frame.displayHeight };
      return new VF(inp.frame, { timestamp: job.ts, duration: dur, visibleRect: { x: r.x, y: r.y, width: Math.min(r.width, sw), height: Math.min(r.height, sh) } });
    }
    return new VF(inp.data, {
      format: "NV12",
      codedWidth: inp.pitch,
      codedHeight: inp.height,
      timestamp: job.ts,
      duration: dur,
      colorSpace: inp.colorSpace ?? GUEST_COLOUR,
      visibleRect: { x: 0, y: 0, width: vw, height: vh },
      layout: [{ offset: 0, stride: inp.pitch }, { offset: inp.uv, stride: inp.pitch }]
    });
  }
  #output(c, enc, chunk) {
    if (enc !== c.encoder || this.#closed) return;
    const job = c.inflight.get(chunk.timestamp);
    if (!job) return;
    c.inflight.delete(chunk.timestamp);
    c.everOutput = true;
    c.fails = 0;
    const st = this.#h.stats;
    try {
      if (chunk.byteLength > CHUNK_MAX) throw new Error(`a chunk of ${chunk.byteLength} bytes (at most ${CHUNK_MAX})`);
      let data = new Uint8Array(chunk.byteLength);
      chunk.copyTo(data);
      const key = chunk.type === "key";
      if (c.adapter.chunk) data = c.adapter.chunk(data, key);
      const l = now() - job.t0;
      c.latency = c.latency ? 0.8 * c.latency + 0.2 * l : l;
      c.info.latencyMs = Math.round(c.latency * 10) / 10;
      st.chunks++;
      st.codedBytes += data.length;
      c.info.chunks++;
      c.info.bytes += data.length;
      if (key) st.keyFrames++, c.info.keyFrames++;
      this.#release(job);
      this.#notice({ ev: "coded", pic: job.pic, key, ...job.kept ? { kept: true } : {} }, data);
    } catch (e) {
      this.#fail(c, job, errText(e));
    }
    this.#progress(c);
    if (c.closing) this.#retire(c);
  }
  /** The encoder failed or was reclaimed: made again, and the pictures it owed encoded again (the first a key frame). */
  #failed(c, enc, err) {
    if (enc !== c.encoder) return;
    const reclaimed = err?.name === "QuotaExceededError";
    c.encoder = null;
    this.#h.stats.encoders--;
    if (reclaimed) this.#h.stats.reclaims++;
    else this.#h.stats.errors++;
    if (this.#h.verbose) this.#h.log(reclaimed ? `[va] the browser reclaimed the encoder (${c.kind.label} ${c.frameW}x${c.frameH}): ${errText(err)}; made again, a key frame next` : `[va] encoder error (${c.kind.label} ${c.frameW}x${c.frameH}): ${err?.name ?? "Error"}: ${errText(err)}`);
    if (!reclaimed && !c.everOutput && c.rung + 1 < c.ladder.length) this.#fallback(c, err);
    this.#recover(c, errText(err), !reclaimed);
  }
  #fallback(c, err) {
    const from = c.ladder[c.rung];
    c.rung++;
    c.configKey = "";
    this.#h.stats.fallbacks++;
    this.#h.log(`[host] va: ${c.kind.label} encoder failed before its first chunk with ${from} (${errText(err)}): trying ${c.ladder[c.rung]}`);
  }
  /** The pictures the encoder owed go to a new one (first a key frame), unless encoders failed RECOVER_MAX times in a row without an output: then they fail. */
  #recover(c, why2, counts = true) {
    const owed = [...c.inflight.values()].sort((a, b) => a.seq - b.seq);
    c.inflight.clear();
    this.#closeEncoder(c);
    if (this.#closed) return;
    if (counts && ++c.fails > RECOVER_MAX) {
      for (const j of owed) this.#fail(c, j, `the encoder failed again: ${why2}`);
      c.fails = RECOVER_MAX;
      return;
    }
    if (!owed.length) return;
    this.#h.stats.recoveries++;
    c.info.recoveries++;
    c.queue.unshift(...owed);
    this.#pump(c);
  }
  /** A picture fails: the guest's coded buffer gets nothing and its sync an error. */
  #fail(c, job, why2) {
    this.#release(job);
    this.#h.stats.failed++;
    c.info.failed++;
    this.#notice({ ev: "coded", pic: job.pic, err: why2 });
  }
  #release(job) {
    if (job.input?.kind === "frame") {
      try {
        job.input.frame.close();
      } catch {
      }
    }
    job.input = null;
  }
  #notice(obj, bin) {
    if (!this.#closed) this.#h.out(obj, bin);
  }
  /** The stall timer: runs while the encoder has pictures, restarted by every input and output. */
  #progress(c) {
    if (c.timer) clearTimeout(c.timer);
    c.timer = null;
    if (!c.inflight.size || this.#closed) return;
    const [lo, hi, first] = STALL;
    const ms = c.latency ? Math.min(hi, Math.max(lo, 8 * c.latency + 20)) : first;
    c.timer = setTimeout(() => this.#stall(c), ms);
  }
  /** No output for a while with pictures in the encoder: flushed (an encoder holding output gives it); pictures the flush does not give go to a new encoder. */
  #stall(c, forced = false) {
    if (forced && c.timer) clearTimeout(c.timer);
    c.timer = null;
    const enc = c.encoder;
    if (this.#closed || !enc || !c.inflight.size || c.flushing === enc) return;
    if (!forced && (enc.encodeQueueSize ?? 0) > 0) return this.#progress(c);
    this.#h.stats.flushes++;
    if (!forced) this.#h.log(`[host] va: the ${c.kind.label} encoder held its output with nothing queued: flushed`);
    c.flushing = enc;
    c.flushSeq = c.seq;
    const done = () => {
      if (c.flushing === enc) c.flushing = null;
      if (c.encoder !== enc) return;
      const lost = [...c.inflight.values()].filter((j) => j.seq <= c.flushSeq);
      if (lost.length) this.#recover(c, "the flush gave no chunk for them");
      else this.#progress(c);
    };
    enc.flush().then(done, () => {
      if (c.flushing === enc) c.flushing = null;
    });
  }
  /** A context the app destroyed: once its pictures are done (or none can be), the encoder is closed. */
  #retire(c) {
    if (c.queue.length) return;
    const enc = c.encoder;
    if (enc && c.inflight.size) {
      if (c.flushing === enc) return;
      c.flushing = enc;
      const done = () => {
        for (const j of c.inflight.values()) this.#fail(c, j, "its context was destroyed before the encoder gave it");
        c.inflight.clear();
        this.#drop(c, "its context was destroyed");
      };
      enc.flush().then(done, done);
      return;
    }
    this.#drop(c, "its context was destroyed");
  }
  #drop(c, why2) {
    if (c.timer) clearTimeout(c.timer);
    c.timer = null;
    this.#closeEncoder(c);
    for (const j of [...c.queue, ...c.inflight.values()]) {
      if (this.#closed) this.#release(j);
      else this.#fail(c, j, why2);
    }
    c.queue = [];
    c.inflight.clear();
    if (this.#h.open.delete(c.info)) {
      this.#h.stats.contexts--;
      c.info.open = false;
      this.#h.closed.push(c.info);
      if (this.#h.closed.length > CLOSED_KEPT) this.#h.closed.shift();
    }
  }
  /** @internal test hook (VaHost.inject): now on every encode context, or after every `every` pictures, `count` times. */
  inject(what, count, every) {
    if (what !== "reclaim" && what !== "error" && what !== "flush") {
      if (!what) this.#injections = [];
      return;
    }
    if (every > 0) this.#injections.push({ what, every, left: count, n: 0 });
    else for (const c of this.#ctxs.values()) this.#inject(c, what);
  }
  #due() {
    const out = [];
    for (const j of this.#injections) if (j.left > 0 && ++j.n % j.every === 0) j.left--, out.push(j.what);
    if (out.length) this.#injections = this.#injections.filter((j) => j.left > 0);
    return out;
  }
  #inject(c, what) {
    const enc = c.encoder;
    if (!enc) return;
    if (what === "flush") return this.#stall(c, true);
    try {
      enc.close();
    } catch {
    }
    const e = new Error(what === "reclaim" ? "Codec reclaimed due to inactivity (test)." : "Encoding error (test).");
    e.name = what === "reclaim" ? "QuotaExceededError" : "EncodingError";
    this.#failed(c, enc, e);
  }
};

// src/va-h264.ts
function nalUnit(type, refIdc, rbsp) {
  const out = [refIdc << 5 | type];
  let zeros = 0;
  for (const b of rbsp) {
    if (zeros >= 2 && b <= 3) {
      out.push(3);
      zeros = 0;
    }
    out.push(b);
    zeros = b === 0 ? zeros + 1 : 0;
  }
  if (zeros) out.push(3);
  return Uint8Array.from(out);
}
function unescapeRbsp(nal, start = 1, limit = Infinity) {
  const out = [];
  let zeros = 0;
  for (let i = start; i < nal.length && out.length < limit; i++) {
    const b = nal[i];
    if (zeros >= 2 && b === 3) {
      zeros = 0;
      continue;
    }
    out.push(b);
    zeros = b === 0 ? zeros + 1 : 0;
  }
  return Uint8Array.from(out);
}
var ZIGZAG4 = [0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15];
var ZIGZAG8 = [
  0,
  1,
  8,
  16,
  9,
  2,
  3,
  10,
  17,
  24,
  32,
  25,
  18,
  11,
  4,
  5,
  12,
  19,
  26,
  33,
  40,
  48,
  41,
  34,
  27,
  20,
  13,
  6,
  7,
  14,
  21,
  28,
  35,
  42,
  49,
  56,
  57,
  50,
  43,
  36,
  29,
  22,
  15,
  23,
  30,
  37,
  44,
  51,
  58,
  59,
  52,
  45,
  38,
  31,
  39,
  46,
  53,
  60,
  61,
  54,
  47,
  55,
  62,
  63
];
function writeScalingLists(w, lists, count) {
  for (let i = 0; i < count; i++) {
    const l = lists[i] ?? null;
    w.u(1, l ? 1 : 0);
    if (!l) continue;
    const scan = i < 6 ? ZIGZAG4 : ZIGZAG8;
    let last = 8;
    for (let j = 0; j < scan.length; j++) {
      const v = l[scan[j]];
      w.se((v - last + 128 & 255) - 128);
      last = v;
    }
  }
}
var HIGH_SPS = /* @__PURE__ */ new Set([100, 110, 122, 244, 44, 83, 86, 118, 128, 138, 139, 134, 135]);
var b1 = (v) => v ? 1 : 0;
function writeSps(s) {
  const w = new BitWriter();
  w.u(8, s.profileIdc);
  w.u(8, s.constraintFlags);
  w.u(8, s.levelIdc);
  w.ue(s.spsId);
  if (HIGH_SPS.has(s.profileIdc)) {
    w.ue(s.chromaFormatIdc);
    if (s.chromaFormatIdc === 3) w.u(1, b1(s.separateColourPlane));
    w.ue(s.bitDepthLuma - 8);
    w.ue(s.bitDepthChroma - 8);
    w.u(1, b1(s.qpprimeYZeroTransformBypass));
    w.u(1, b1(!!s.scaling));
    if (s.scaling) writeScalingLists(w, s.scaling, s.chromaFormatIdc !== 3 ? 8 : 12);
  }
  w.ue(s.log2MaxFrameNum - 4);
  w.ue(s.pocType);
  if (s.pocType === 0) w.ue(s.log2MaxPocLsb - 4);
  else if (s.pocType === 1) {
    w.u(1, b1(s.deltaPicOrderAlwaysZero));
    w.se(s.offsetForNonRefPic);
    w.se(s.offsetForTopToBottomField);
    w.ue(s.offsetForRefFrame.length);
    for (const o of s.offsetForRefFrame) w.se(o);
  }
  w.ue(s.maxNumRefFrames);
  w.u(1, b1(s.gapsInFrameNumAllowed));
  w.ue(s.widthMbs - 1);
  w.ue(s.heightMapUnits - 1);
  w.u(1, b1(s.frameMbsOnly));
  if (!s.frameMbsOnly) w.u(1, b1(s.mbAdaptiveFrameField));
  w.u(1, b1(s.direct8x8Inference));
  w.u(1, b1(!!s.crop));
  if (s.crop) {
    w.ue(s.crop.left);
    w.ue(s.crop.right);
    w.ue(s.crop.top);
    w.ue(s.crop.bottom);
  }
  w.u(1, b1(!!s.vui));
  if (s.vui) {
    for (let i = 0; i < 8; i++) w.u(1, 0);
    const br = s.vui.bitstreamRestriction;
    w.u(1, b1(!!br));
    if (br) {
      w.u(1, 1);
      w.ue(0);
      w.ue(0);
      w.ue(15);
      w.ue(15);
      w.ue(br.maxNumReorderFrames);
      w.ue(br.maxDecFrameBuffering);
    }
  }
  w.trailing();
  return w.bytes();
}
function writePps(p, chromaFormatIdc = 1) {
  const w = new BitWriter();
  w.ue(p.ppsId);
  w.ue(p.spsId);
  w.u(1, b1(p.entropyCodingMode));
  w.u(1, b1(p.bottomFieldPicOrderInFramePresent));
  w.ue(0);
  w.ue(p.numRefIdxL0Default - 1);
  w.ue(p.numRefIdxL1Default - 1);
  w.u(1, b1(p.weightedPred));
  w.u(2, p.weightedBipredIdc);
  w.se(p.picInitQp - 26);
  w.se(p.picInitQs - 26);
  w.se(p.chromaQpIndexOffset);
  w.u(1, b1(p.deblockingFilterControlPresent));
  w.u(1, b1(p.constrainedIntraPred));
  w.u(1, b1(p.redundantPicCntPresent));
  if (p.extended) {
    w.u(1, b1(p.transform8x8Mode));
    w.u(1, b1(!!p.scaling));
    if (p.scaling) writeScalingLists(w, p.scaling, 6 + (chromaFormatIdc !== 3 ? 2 : 6) * b1(p.transform8x8Mode));
    w.se(p.secondChromaQpIndexOffset);
  }
  w.trailing();
  return w.bytes();
}
function avcCodecString(s) {
  const h = (v) => v.toString(16).toUpperCase().padStart(2, "0");
  return `avc1.${h(s.profileIdc)}${h(s.constraintFlags)}${h(s.levelIdc)}`;
}
function parseSliceHeader(nal, ctx, full) {
  if (!nal.length || nal[0] & 128) throw new Error("not a NAL unit (forbidden_zero_bit)");
  const nalType = nal[0] & 31, refIdc = nal[0] >> 5 & 3;
  if (nalType !== 1 && nalType !== 5) {
    const what = nalType >= 2 && nalType <= 4 ? "data partitioning (Extended profile)" : nalType === 20 || nalType === 21 ? "MVC/3D slices" : `NAL unit type ${nalType}`;
    throw new Error(`${what} is not supported`);
  }
  const r = new BitReader(unescapeRbsp(nal, 1, 4096));
  const firstMb = r.ue(), rawType = r.ue(), ppsId = r.ue();
  if (rawType > 9) throw new Error(`a bad slice_type ${rawType}`);
  if (ppsId > 255) throw new Error(`a bad pic_parameter_set_id ${ppsId}`);
  const s = { nalType, refIdc, firstMb, sliceType: rawType % 5, ppsId };
  if (!ctx) return s;
  if (ctx.separateColourPlane) r.u(2);
  s.frameNum = r.u(ctx.log2MaxFrameNum);
  s.fieldPic = false;
  if (!ctx.frameMbsOnly && (s.fieldPic = !!r.u(1))) s.bottomField = !!r.u(1);
  if (nalType === 5) s.idrPicId = r.ue();
  if (ctx.pocType === 0) {
    s.pocLsb = r.u(ctx.log2MaxPocLsb);
    if (ctx.bottomFieldPicOrderInFramePresent && !s.fieldPic) r.se();
  } else if (ctx.pocType === 1 && !ctx.deltaPicOrderAlwaysZero) {
    r.se();
    if (ctx.bottomFieldPicOrderInFramePresent && !s.fieldPic) r.se();
  }
  if (ctx.redundantPicCntPresent) r.ue();
  const st = s.sliceType, isB = st === 1, isP = st === 0 || st === 3;
  if (isB) s.directSpatial = !!r.u(1);
  s.override = false;
  if (isP || isB) {
    if (s.override = !!r.u(1)) {
      s.numRefIdxL0 = r.ue() + 1;
      if (isB) s.numRefIdxL1 = r.ue() + 1;
    }
  }
  if (!full) return s;
  const l0 = s.numRefIdxL0 ?? full.counts[0], l1 = s.numRefIdxL1 ?? full.counts[1];
  const mod = () => {
    if (!r.u(1)) return;
    for (let n = 0; ; n++) {
      const idc = r.ue();
      if (idc === 3) break;
      if (idc > 5 || n > 100) throw new Error(`a bad modification_of_pic_nums_idc ${idc}`);
      r.ue();
    }
  };
  if (st !== 2 && st !== 4) mod();
  if (isB) mod();
  if (ctx.weightedPred && isP || ctx.weightedBipredIdc === 1 && isB) {
    r.ue();
    if (ctx.chromaArrayType) r.ue();
    for (let list = 0; list < (isB ? 2 : 1); list++)
      for (let i = 0; i < (list ? l1 : l0); i++) {
        if (r.u(1)) r.se(), r.se();
        if (ctx.chromaArrayType && r.u(1)) r.se(), r.se(), r.se(), r.se();
      }
  }
  s.mmco5 = false;
  if (refIdc) {
    if (nalType === 5) {
      s.noOutputOfPriorPics = !!r.u(1);
      r.u(1);
    } else if (r.u(1)) {
      for (let n = 0; ; n++) {
        const op = r.ue();
        if (op === 0) break;
        if (op > 6 || n > 100) throw new Error(`a bad memory_management_control_operation ${op}`);
        if (op === 5) s.mmco5 = true;
        if (op === 1 || op === 3) r.ue();
        if (op === 2) r.ue();
        if (op === 3 || op === 6) r.ue();
        if (op === 4) r.ue();
      }
    }
  }
  return s;
}
var VA_H264_PIC_SIZE = 672;
function vaPic(dv, o) {
  return { surface: dv.getUint32(o, true), frameIdx: dv.getUint32(o + 4, true), flags: dv.getUint32(o + 8, true), top: dv.getInt32(o + 12, true), bottom: dv.getInt32(o + 16, true) };
}
function parseVaH264PicParams(d) {
  if (d.length < 640) throw new Error(`picture parameters of ${d.length} bytes (VAPictureParameterBufferH264 is ${VA_H264_PIC_SIZE})`);
  const dv = new DataView(d.buffer, d.byteOffset, d.byteLength);
  const seq = dv.getUint32(620, true), pic = dv.getUint32(632, true);
  const bits = (v, at, n) => v >>> at & (1 << n) - 1;
  return {
    curr: vaPic(dv, 0),
    refs: Array.from({ length: 16 }, (_, i) => vaPic(dv, 36 + 36 * i)),
    widthMbs: dv.getUint16(612, true) + 1,
    heightMbs: dv.getUint16(614, true) + 1,
    bitDepthLuma: d[616] + 8,
    bitDepthChroma: d[617] + 8,
    numRefFrames: d[618],
    chromaFormatIdc: bits(seq, 0, 2),
    separateColourPlane: !!bits(seq, 2, 1),
    gapsInFrameNumAllowed: !!bits(seq, 3, 1),
    frameMbsOnly: !!bits(seq, 4, 1),
    mbAdaptiveFrameField: !!bits(seq, 5, 1),
    direct8x8Inference: !!bits(seq, 6, 1),
    minLumaBiPred8x8: !!bits(seq, 7, 1),
    log2MaxFrameNum: bits(seq, 8, 4) + 4,
    pocType: bits(seq, 12, 2),
    log2MaxPocLsb: bits(seq, 14, 4) + 4,
    deltaPicOrderAlwaysZero: !!bits(seq, 18, 1),
    numSliceGroups: d[624] + 1,
    picInitQp: dv.getInt8(628) + 26,
    picInitQs: dv.getInt8(629) + 26,
    chromaQpIndexOffset: dv.getInt8(630),
    secondChromaQpIndexOffset: dv.getInt8(631),
    entropyCodingMode: !!bits(pic, 0, 1),
    weightedPred: !!bits(pic, 1, 1),
    weightedBipredIdc: bits(pic, 2, 2),
    transform8x8Mode: !!bits(pic, 4, 1),
    fieldPic: !!bits(pic, 5, 1),
    constrainedIntraPred: !!bits(pic, 6, 1),
    bottomFieldPicOrderInFramePresent: !!bits(pic, 7, 1),
    deblockingFilterControlPresent: !!bits(pic, 8, 1),
    redundantPicCntPresent: !!bits(pic, 9, 1),
    referencePic: !!bits(pic, 10, 1),
    frameNum: dv.getUint16(636, true)
  };
}
function parseVaH264Iq(d) {
  if (!d || d.length < 224) return null;
  const lists = [];
  for (let i = 0; i < 6; i++) lists.push([...d.subarray(16 * i, 16 * i + 16)]);
  for (let i = 0; i < 2; i++) lists.push([...d.subarray(96 + 64 * i, 96 + 64 * i + 64)]);
  if (lists.every((l) => l.every((v) => v === 16)) || lists.some((l) => l.some((v) => v === 0))) return null;
  return lists;
}
function vaH264Slices(p) {
  const out = [];
  let params = null;
  for (const b of p.bufs) {
    if (b.type === VA_BUF.sliceParameter) {
      if (b.size < 28) throw new Error(`slice parameters of ${b.size} bytes`);
      params = b;
    } else if (b.type === VA_BUF.sliceData) {
      if (!params) throw new Error("slice data without slice parameters");
      const dv = new DataView(params.data.buffer, params.data.byteOffset, params.data.byteLength);
      let total = 0;
      for (let i = 0; i < params.num; i++) {
        const o = i * params.size, size = dv.getUint32(o, true), off = dv.getUint32(o + 4, true);
        if (off + size > b.data.length) throw new Error(`slice ${out.length}: bytes ${off} to ${off + size} of a slice data buffer of ${b.data.length}`);
        if ((total += size) > b.data.length) throw new Error(`slices of more bytes than their slice data buffer's ${b.data.length}`);
        let nal = b.data.subarray(off, off + size);
        if (nal.length > 3 && nal[0] === 0 && nal[1] === 0 && (nal[2] === 1 || nal[2] === 0 && nal[3] === 1)) nal = nal.subarray(nal[2] === 1 ? 3 : 4);
        out.push({ firstMb: dv.getUint16(o + 14, true), sliceType: params.data[o + 16] % 5, numRefIdxL0: params.data[o + 18] + 1, numRefIdxL1: params.data[o + 19] + 1, nal });
      }
      params = null;
    }
  }
  return out;
}
var DPB = 16;
var OutputModel = class _OutputModel {
  delayed = [];
  #next = -Infinity;
  #lastPocs = new Array(DPB).fill(-Infinity);
  #hasB = 0;
  clone() {
    const m = new _OutputModel();
    m.delayed = this.delayed.slice();
    m.#next = this.#next;
    m.#lastPocs = this.#lastPocs.slice();
    m.#hasB = this.#hasB;
    return m;
  }
  /** The picture decoded: what is output, and what is dropped. */
  push(p, reorder) {
    const cur = { ...p };
    this.#hasB = Math.max(this.#hasB, reorder);
    const lp = this.#lastPocs;
    let i = 0;
    for (; ; i++) {
      if (i === DPB || cur.poc < lp[i]) {
        if (i) lp[i - 1] = cur.poc;
        break;
      } else if (i) lp[i - 1] = lp[i];
    }
    if (i === 0) {
      lp.fill(-Infinity);
      lp[0] = cur.poc;
      cur.mmco = true;
    }
    const d = this.delayed;
    d.push(cur);
    const pics = d.length;
    let out = d[0], idx = 0;
    for (let j = 1; j < d.length && !d[j].key && !d[j].mmco; j++)
      if (d[j].poc < out.poc) {
        out = d[j];
        idx = j;
      }
    if (this.#hasB === 0 && (d[0].key || d[0].mmco)) this.#next = -Infinity;
    const ooo = out.poc < this.#next;
    if (ooo || pics > this.#hasB) d.splice(idx, 1);
    if (!ooo && pics > this.#hasB) {
      this.#next = idx === 0 && d[0] && (d[0].key || d[0].mmco) ? -Infinity : out.poc;
      return { out, dropped: null };
    }
    return { out: null, dropped: ooo ? out : null };
  }
  held(pic) {
    return this.delayed.some((p) => p.pic === pic);
  }
};
function leastReorder(pics, from = 0) {
  for (let r = from; r < DPB; r++) {
    const m = new OutputModel();
    if (pics.every((p) => !m.push(p, r).dropped)) return r;
  }
  return DPB;
}
var LEVELS = [
  [30, 1620, 8100],
  [31, 3600, 18e3],
  [32, 5120, 20480],
  [40, 8192, 32768],
  [41, 8192, 32768],
  [42, 8704, 34816],
  [50, 22080, 110400],
  [51, 36864, 184320],
  [52, 36864, 184320],
  [60, 139264, 696320],
  [61, 139264, 696320],
  [62, 139264, 696320]
];
function pickLevel(wMbs, hMbs, frames, min31 = false) {
  const fs = wMbs * hMbs;
  for (const [level, maxFs, maxDpbMbs] of LEVELS) {
    if (min31 && level < 31) continue;
    if (fs > maxFs || wMbs * wMbs > 8 * maxFs || hMbs * hMbs > 8 * maxFs) continue;
    const dpb = Math.min(DPB, Math.floor(maxDpbMbs / fs));
    if (dpb >= frames) return { level, dpb };
  }
  return { level: 62, dpb: DPB };
}
var PROFILES = { cb: { idc: 66, flags: 192 }, main: { idc: 77, flags: 64 }, high: { idc: 100, flags: 0 } };
function concatAll(parts) {
  let n = 0;
  for (const p of parts) n += p.length;
  const out = new Uint8Array(n);
  n = 0;
  for (const p of parts) out.set(p, n), n += p.length;
  return out;
}
var START = new Uint8Array([0, 0, 0, 1]);
function annexB(units) {
  return concatAll(units.flatMap((u) => [START, u]));
}
function lengthPrefixed(units) {
  return concatAll(units.flatMap((u) => [Uint8Array.of(u.length >>> 24, u.length >> 16 & 255, u.length >> 8 & 255, u.length & 255), u]));
}
function avcC(sps, pps) {
  const out = [1, sps[1], sps[2], sps[3], 255, 225, sps.length >> 8, sps.length & 255, ...sps, 1, pps.length >> 8, pps.length & 255, ...pps];
  if (HIGH_SPS.has(sps[1])) out.push(253, 248, 248, 0);
  return Uint8Array.from(out);
}
var VARIANTS = ["annexb", "avcc", "annexb-novui"];
function h264Adapter(vaProfile, log, initial = "model", holdExtra = 0) {
  let profileIdc = PROFILES[vaProfile].idc;
  let reorder = 0, raises = 0, variant = 0;
  let mode = initial;
  let period = [];
  let periodIndex = 0;
  let periodReorder = 0, periodFrom = 0;
  let model = new OutputModel();
  let lastConfig = null;
  let config = null;
  let lastPp = null;
  let lastRef = null;
  let oddPoc = false;
  let fillerPps = -1;
  const defaults = /* @__PURE__ */ new Map();
  const warned = /* @__PURE__ */ new Set();
  const warn = (m) => {
    if (!warned.has(m)) warned.add(m), log?.(`[host] va: H.264: ${m}`);
  };
  const vui = () => VARIANTS[variant] !== "annexb-novui";
  const pack = (units) => VARIANTS[variant] === "avcc" ? lengthPrefixed(units) : annexB(units);
  const orderOf = (poc) => periodIndex * 2 ** 24 + Math.max(-(2 ** 23), Math.min(2 ** 23 - 1, poc)) + 2 ** 23;
  const spsOf = (pp) => {
    const heightMapUnits = pp.frameMbsOnly ? pp.heightMbs : pp.heightMbs >> 1;
    const declared = Math.min(DPB, reorder + holdExtra), frames = Math.max(pp.numRefFrames, declared, 1);
    const { level, dpb } = pickLevel(pp.widthMbs, pp.heightMbs, frames, pp.minLumaBiPred8x8);
    const flags = profileIdc === 66 ? 192 : profileIdc === 77 ? 64 : 0;
    const maxDecFrameBuffering = mode === "conservative" ? frames : dpb;
    return {
      profileIdc,
      constraintFlags: flags,
      levelIdc: level,
      spsId: 0,
      chromaFormatIdc: 1,
      separateColourPlane: false,
      bitDepthLuma: 8,
      bitDepthChroma: 8,
      qpprimeYZeroTransformBypass: false,
      scaling: null,
      log2MaxFrameNum: pp.log2MaxFrameNum,
      pocType: pp.pocType,
      log2MaxPocLsb: pp.log2MaxPocLsb,
      deltaPicOrderAlwaysZero: pp.deltaPicOrderAlwaysZero,
      offsetForNonRefPic: 0,
      offsetForTopToBottomField: 0,
      offsetForRefFrame: [],
      maxNumRefFrames: pp.numRefFrames,
      gapsInFrameNumAllowed: pp.gapsInFrameNumAllowed,
      widthMbs: pp.widthMbs,
      heightMapUnits,
      frameMbsOnly: pp.frameMbsOnly,
      mbAdaptiveFrameField: pp.mbAdaptiveFrameField,
      direct8x8Inference: pp.direct8x8Inference,
      crop: null,
      vui: vui() ? { bitstreamRestriction: { maxNumReorderFrames: declared, maxDecFrameBuffering } } : null
    };
  };
  const remodel = (upto = period.length) => {
    model = new OutputModel();
    for (const q of period.slice(0, upto)) model.push(q, reorder);
  };
  const makeConfig = (pp, ppsNal) => {
    const spsNal = nalUnit(7, 3, writeSps(spsOf(pp)));
    const codec = avcCodecString(spsOf(pp));
    return VARIANTS[variant] === "avcc" ? { codec, description: avcC(spsNal, ppsNal) } : { codec };
  };
  let lastPpsNal = null;
  return {
    config: () => lastPp && lastPpsNal ? makeConfig(lastPp, lastPpsNal) : config,
    held: (pic) => mode === "model" && model.held(pic),
    mode: () => mode,
    reset() {
      remodel();
    },
    state: () => ({ reorder, profileIdc, raises, mode, packaging: VARIANTS[variant] }),
    info: () => ({ reorder, profileIdc, packaging: VARIANTS[variant], raises }),
    variants: VARIANTS.length,
    variant(i) {
      variant = i;
      if (!vui() && mode === "model") {
        mode = "conservative";
        warn("decoded without the VUI: conservative mode");
      }
    },
    probe(i) {
      const sps = nalUnit(7, 3, writeSps({
        profileIdc: PROFILES[vaProfile].idc,
        constraintFlags: PROFILES[vaProfile].flags,
        levelIdc: 40,
        spsId: 0,
        chromaFormatIdc: 1,
        separateColourPlane: false,
        bitDepthLuma: 8,
        bitDepthChroma: 8,
        qpprimeYZeroTransformBypass: false,
        scaling: null,
        log2MaxFrameNum: 4,
        pocType: 0,
        log2MaxPocLsb: 6,
        deltaPicOrderAlwaysZero: false,
        offsetForNonRefPic: 0,
        offsetForTopToBottomField: 0,
        offsetForRefFrame: [],
        maxNumRefFrames: 4,
        gapsInFrameNumAllowed: false,
        widthMbs: 120,
        heightMapUnits: 68,
        frameMbsOnly: true,
        mbAdaptiveFrameField: false,
        direct8x8Inference: true,
        crop: null,
        vui: VARIANTS[i] === "annexb-novui" ? null : { bitstreamRestriction: { maxNumReorderFrames: 2, maxDecFrameBuffering: 4 } }
      }));
      const pps = nalUnit(8, 3, writePps({
        ppsId: 0,
        spsId: 0,
        entropyCodingMode: vaProfile !== "cb",
        bottomFieldPicOrderInFramePresent: false,
        numRefIdxL0Default: 1,
        numRefIdxL1Default: 1,
        weightedPred: false,
        weightedBipredIdc: 0,
        picInitQp: 26,
        picInitQs: 26,
        chromaQpIndexOffset: 0,
        deblockingFilterControlPresent: true,
        constrainedIntraPred: false,
        redundantPicCntPresent: false,
        extended: false,
        transform8x8Mode: false,
        scaling: null,
        secondChromaQpIndexOffset: 0
      }));
      const codec = avcCodecString({ profileIdc: PROFILES[vaProfile].idc, constraintFlags: PROFILES[vaProfile].flags, levelIdc: 40 });
      return VARIANTS[i] === "avcc" ? { codec, description: avcC(sps, pps) } : { codec };
    },
    conservative(why2) {
      if (mode === "conservative") return false;
      mode = "conservative";
      const r = periodReorder;
      log?.(`[host] va: H.264: conservative mode (${why2}): max_num_reorder_frames ${reorder} -> ${r} (the stream's own), max_dec_frame_buffering the least the SPS allows`);
      reorder = r;
      remodel();
      return true;
    },
    dropped(pics) {
      if (!vui() || reorder >= DPB) return false;
      const r = Math.min(DPB, Math.max(reorder + 1, periodReorder));
      log?.(`[host] va: H.264: the decoder dropped ${pics.length} picture(s): max_num_reorder_frames ${reorder} -> ${r}`);
      reorder = r;
      raises++;
      remodel();
      return true;
    },
    filler(pic, given) {
      if (given) return null;
      const pp = lastPp;
      if (mode !== "conservative" || !pp || !pp.frameMbsOnly || !lastRef || pp.numRefFrames < 1 || pp.pocType === 0 && oddPoc || pp.pocType === 1) return null;
      const x = period.find((q) => q.pic === pic);
      if (!x) return null;
      const target = pp.pocType === 2 ? lastRef.poc + 1 : x.poc + 1;
      if (target <= x.poc) return null;
      const max = 2 ** pp.log2MaxPocLsb, lsb = (target % max + max) % max;
      let msb = lastRef.msb;
      if (lsb < lastRef.lsb && lastRef.lsb - lsb >= max / 2) msb += max;
      else if (lsb > lastRef.lsb && lsb - lastRef.lsb > max / 2) msb -= max;
      if (pp.pocType === 0 && msb + lsb !== target) return null;
      if (fillerPps < 0) {
        for (let id = 255; id >= 0 && fillerPps < 0; id--) if (!defaults.has(id)) fillerPps = id;
        if (fillerPps < 0) return null;
      }
      const ppsNal = nalUnit(8, 3, writePps({
        ppsId: fillerPps,
        spsId: 0,
        entropyCodingMode: false,
        bottomFieldPicOrderInFramePresent: false,
        numRefIdxL0Default: 1,
        numRefIdxL1Default: 1,
        weightedPred: false,
        weightedBipredIdc: 0,
        picInitQp: 26,
        picInitQs: 26,
        chromaQpIndexOffset: 0,
        deblockingFilterControlPresent: true,
        constrainedIntraPred: false,
        redundantPicCntPresent: false,
        extended: false,
        transform8x8Mode: false,
        scaling: null,
        secondChromaQpIndexOffset: 0
      }));
      const w = new BitWriter();
      w.ue(0);
      w.ue(0);
      w.ue(fillerPps);
      w.u(pp.log2MaxFrameNum, (lastRef.frameNum + 1) % 2 ** pp.log2MaxFrameNum);
      if (pp.pocType === 0) w.u(pp.log2MaxPocLsb, lsb);
      w.u(1, 0);
      w.u(1, 0);
      w.se(0);
      w.ue(1);
      w.ue(pp.widthMbs * pp.heightMbs);
      w.trailing();
      return { data: pack([ppsNal, nalUnit(1, 0, w.bytes())]), key: false, output: false, added: true, order: orderOf(target) };
    },
    picture(p) {
      const pb = p.bufs.find((b) => b.type === VA_BUF.picture);
      if (!pb) throw new Error("no picture parameters");
      const pp = parseVaH264PicParams(pb.data);
      if (pp.fieldPic) throw new Error("field pictures (PAFF interlacing) are not supported");
      if (pp.chromaFormatIdc !== 1) throw new Error(`chroma_format_idc ${pp.chromaFormatIdc} (only 4:2:0 is supported)`);
      if (pp.bitDepthLuma !== 8 || pp.bitDepthChroma !== 8) throw new Error(`a bit depth of ${pp.bitDepthLuma}/${pp.bitDepthChroma} (only 8 is supported)`);
      if (pp.numSliceGroups > 1) throw new Error("slice groups (FMO) are not supported");
      if (pp.pocType === 1) throw new Error("pic_order_cnt_type 1 is not supported (VA does not carry its offsets)");
      if (pp.pocType > 2) throw new Error(`a bad pic_order_cnt_type ${pp.pocType}`);
      if (!pp.frameMbsOnly && pp.heightMbs < 2) throw new Error(`a frame of ${pp.heightMbs} MB row(s) without frame_mbs_only`);
      const iq = parseVaH264Iq(p.bufs.find((b) => b.type === VA_BUF.iqMatrix)?.data ?? null);
      const slices = vaH264Slices(p);
      if (!slices.length) throw new Error("no slices");
      const ctx = { ...pp, chromaArrayType: 1 };
      let first = null;
      let l0 = null, l1 = null, anyB = false;
      for (const sl of slices) {
        const h = parseSliceHeader(sl.nal, ctx, first ? void 0 : { counts: [sl.numRefIdxL0, sl.numRefIdxL1] });
        if (h.firstMb !== sl.firstMb || h.sliceType !== sl.sliceType)
          throw new Error(`slice header (first_mb ${h.firstMb}, slice_type ${h.sliceType}) and VA's slice parameters (${sl.firstMb}, ${sl.sliceType}) differ`);
        if (first && (h.ppsId !== first.ppsId || h.nalType !== first.nalType)) throw new Error("slices of one picture with different PPS ids or NAL unit types");
        first ??= h;
        if (h.frameNum !== pp.frameNum) throw new Error(`frame_num ${h.frameNum} in the slice header, ${pp.frameNum} in VA's picture parameters`);
        const isB = h.sliceType === 1, isP = h.sliceType === 0 || h.sliceType === 3;
        anyB ||= isB;
        if ((isP || isB) && !h.override) {
          if (l0 !== null && l0 !== sl.numRefIdxL0) throw new Error("slices disagree on the default reference count");
          l0 = sl.numRefIdxL0;
          if (isB) l1 = sl.numRefIdxL1;
        }
      }
      const f = first;
      const idr = f.nalType === 5;
      if (f.ppsId === fillerPps) fillerPps = -1;
      const known = defaults.get(f.ppsId) ?? [1, 1];
      const dflt = [l0 ?? known[0], l1 ?? known[1]];
      defaults.set(f.ppsId, dflt);
      const needHigh = pp.transform8x8Mode || !!iq || pp.secondChromaQpIndexOffset !== pp.chromaQpIndexOffset;
      const needMain = pp.entropyCodingMode || pp.weightedPred || pp.weightedBipredIdc !== 0 || anyB || !pp.frameMbsOnly;
      const need = needHigh ? 100 : needMain ? 77 : 66;
      let restart = false;
      if (need > profileIdc) {
        warn(`the stream uses ${need === 100 ? "High" : "Main"} profile tools in a ${vaProfile} context: decoded as ${need === 100 ? "High" : "Main"}`);
        profileIdc = need;
        restart = !idr;
      }
      const poc = Math.min(pp.curr.top, pp.curr.bottom);
      if (idr || f.mmco5) periodIndex++;
      const mp = { pic: p.pic, poc: f.mmco5 && !idr ? 0 : poc, key: idr, mmco: !!f.mmco5, order: 0 };
      mp.order = orderOf(mp.poc);
      if (pp.curr.top % 2 || pp.curr.bottom % 2) oddPoc = true;
      if (idr) period = [], periodReorder = 0;
      period.push(mp);
      if (mp.key || mp.mmco) periodFrom = period.length - 1;
      for (let j = periodFrom, n = 0; j < period.length - 1; j++) if (period[j].poc > mp.poc && ++n > periodReorder) periodReorder = n;
      const r = mode === "model" ? model.clone().push(mp, reorder).dropped ? leastReorder(period, reorder + 1) : reorder : Math.max(reorder, periodReorder);
      if (r > reorder && vui()) {
        log?.(`[host] va: H.264: max_num_reorder_frames ${reorder} -> ${r} (picture POC ${mp.poc} would have come out ${mode === "model" ? "of order" : "late"}); the decoder is made again with the stream since the IDR`);
        reorder = r;
        raises++;
        restart = !idr;
      }
      if (restart) remodel(period.length - 1);
      model.push(mp, reorder);
      if (pp.referencePic || idr) lastRef = f.mmco5 ? null : { frameNum: idr ? 0 : pp.frameNum, msb: pp.curr.top - (f.pocLsb ?? 0), lsb: f.pocLsb ?? 0, poc };
      lastPp = pp;
      const pps = {
        ppsId: f.ppsId,
        spsId: 0,
        entropyCodingMode: pp.entropyCodingMode,
        bottomFieldPicOrderInFramePresent: pp.bottomFieldPicOrderInFramePresent,
        numRefIdxL0Default: dflt[0],
        numRefIdxL1Default: dflt[1],
        weightedPred: pp.weightedPred,
        weightedBipredIdc: pp.weightedBipredIdc,
        picInitQp: pp.picInitQp,
        picInitQs: pp.picInitQs,
        chromaQpIndexOffset: pp.chromaQpIndexOffset,
        deblockingFilterControlPresent: pp.deblockingFilterControlPresent,
        constrainedIntraPred: pp.constrainedIntraPred,
        redundantPicCntPresent: pp.redundantPicCntPresent,
        extended: needHigh,
        transform8x8Mode: pp.transform8x8Mode,
        scaling: iq,
        secondChromaQpIndexOffset: pp.secondChromaQpIndexOffset
      };
      const ppsNal = nalUnit(8, 3, writePps(pps));
      lastPpsNal = ppsNal;
      const nals = slices.map((s) => s.nal);
      const build = () => pack([nalUnit(7, 3, writeSps(spsOf(pp))), ppsNal, ...nals]);
      const data = build();
      for (let i = nals.length - 1, at = data.length; i >= 0; i--) nals[i] = data.subarray(at - nals[i].length, at), at -= nals[i].length + 4;
      config = makeConfig(pp, ppsNal);
      const cfgKey = `${config.codec} ${pp.widthMbs}x${pp.heightMbs}`;
      const reconfigure = idr && lastConfig !== null && lastConfig !== cfgKey;
      if (idr) lastConfig = cfgKey;
      return [{ data, key: idr, output: true, order: mp.order, ...reconfigure ? { reconfigure } : {}, ...restart ? { restart } : {}, remake: build }];
    }
  };
}

// src/va-hevc.ts
var VA_HEVC_PIC_SIZE = 604;
var VA_HEVC_PIC_USED = 572;
var VA_HEVC_IQ_USED = 1e3;
var INVALID = 1;
var LONG_TERM = 8;
var ST_CURR_BEFORE = 16;
var ST_CURR_AFTER = 32;
var LT_CURR = 64;
function parseVaHevcPicParams(d) {
  if (d.length < VA_HEVC_PIC_USED) throw new Error(`picture parameters of ${d.length} bytes (VAPictureParameterBufferHEVC is ${VA_HEVC_PIC_SIZE})`);
  const dv = new DataView(d.buffer, d.byteOffset, d.byteLength);
  const u8 = (o) => d[o], s8 = (o) => dv.getInt8(o), u16 = (o) => dv.getUint16(o, true), u322 = (o) => dv.getUint32(o, true);
  const bit = (v, at, n = 1) => v >>> at & (1 << n) - 1;
  const pf = u322(452), sp = u322(556);
  const tiles = !!bit(pf, 14);
  if (tiles && (u8(474) > 19 || u8(475) > 21)) throw new Error(`a bad tile layout of ${u8(474) + 1}x${u8(475) + 1}`);
  return {
    poc: dv.getInt32(4, true),
    refs: Array.from({ length: 15 }, (_, i) => ({ surface: u322(28 + 28 * i), poc: dv.getInt32(28 + 28 * i + 4, true), flags: u322(28 + 28 * i + 8) })).filter((r) => !(r.flags & INVALID) && r.surface !== 4294967295),
    width: u16(448),
    height: u16(450),
    chromaFormatIdc: bit(pf, 0, 2),
    separateColourPlane: !!bit(pf, 2),
    pcm: !!bit(pf, 3),
    scalingList: !!bit(pf, 4),
    transformSkip: !!bit(pf, 5),
    amp: !!bit(pf, 6),
    strongIntraSmoothing: !!bit(pf, 7),
    signDataHiding: !!bit(pf, 8),
    constrainedIntraPred: !!bit(pf, 9),
    cuQpDelta: !!bit(pf, 10),
    weightedPred: !!bit(pf, 11),
    weightedBipred: !!bit(pf, 12),
    transquantBypass: !!bit(pf, 13),
    tiles,
    entropyCodingSync: !!bit(pf, 15),
    loopFilterAcrossSlices: !!bit(pf, 16),
    loopFilterAcrossTiles: !!bit(pf, 17),
    pcmLoopFilterDisabled: !!bit(pf, 18),
    maxDecPicBufferingMinus1: u8(456),
    bitDepthLuma: u8(457) + 8,
    bitDepthChroma: u8(458) + 8,
    pcmBitDepthLuma: u8(459) + 1,
    pcmBitDepthChroma: u8(460) + 1,
    log2MinCb: u8(461) + 3,
    log2DiffMaxMinCb: u8(462),
    log2MinTb: u8(463) + 2,
    log2DiffMaxMinTb: u8(464),
    log2MinPcm: u8(465) + 3,
    log2DiffMaxMinPcm: u8(466),
    maxTransformHierarchyDepthIntra: u8(467),
    maxTransformHierarchyDepthInter: u8(468),
    initQpMinus26: s8(469),
    diffCuQpDeltaDepth: u8(470),
    cbQpOffset: s8(471),
    crQpOffset: s8(472),
    log2ParallelMergeLevelMinus2: u8(473),
    tileColumns: tiles ? Array.from({ length: u8(474) + 1 }, (_, i) => u16(476 + 2 * i) + 1) : [],
    tileRows: tiles ? Array.from({ length: u8(475) + 1 }, (_, i) => u16(514 + 2 * i) + 1) : [],
    listsModification: !!bit(sp, 0),
    longTermRefs: !!bit(sp, 1),
    temporalMvp: !!bit(sp, 2),
    cabacInitPresent: !!bit(sp, 3),
    outputFlagPresent: !!bit(sp, 4),
    dependentSlices: !!bit(sp, 5),
    sliceChromaQpOffsets: !!bit(sp, 6),
    sao: !!bit(sp, 7),
    deblockingOverride: !!bit(sp, 8),
    ppsDeblockingDisabled: !!bit(sp, 9),
    sliceHeaderExtension: !!bit(sp, 10),
    idr: !!bit(sp, 12),
    log2MaxPocLsb: u8(560) + 4,
    numShortTermRefPicSets: u8(561),
    numLongTermRefPicsSps: u8(562),
    numRefIdxL0Default: u8(563) + 1,
    numRefIdxL1Default: u8(564) + 1,
    betaOffsetDiv2: s8(565),
    tcOffsetDiv2: s8(566),
    numExtraSliceHeaderBits: u8(567),
    stRpsBits: u322(568)
  };
}
function parseVaHevcIq(d) {
  if (d.length < VA_HEVC_IQ_USED) throw new Error(`an IQ matrix of ${d.length} bytes`);
  const l = (o, n, k) => Array.from({ length: k }, (_, i) => [...d.subarray(o + n * i, o + n * i + n)]);
  return { lists: [l(0, 16, 6), l(96, 64, 6), l(480, 64, 6), l(864, 64, 2)], dc16: [...d.subarray(992, 998)], dc32: [...d.subarray(998, 1e3)] };
}
function vaHevcSlices(p) {
  const out = [];
  let params = null;
  for (const b of p.bufs) {
    if (b.type === VA_BUF.sliceParameter) {
      if (b.size < 20) throw new Error(`slice parameters of ${b.size} bytes`);
      params = b;
    } else if (b.type === VA_BUF.sliceData) {
      if (!params) throw new Error("slice data without slice parameters");
      const dv = new DataView(params.data.buffer, params.data.byteOffset, params.data.byteLength);
      let total = 0;
      for (let i = 0; i < params.num; i++) {
        const o = i * params.size, size = dv.getUint32(o, true), off = dv.getUint32(o + 4, true);
        if (off + size > b.data.length) throw new Error(`slice ${out.length}: bytes ${off} to ${off + size} of a slice data buffer of ${b.data.length}`);
        if ((total += size) > b.data.length) throw new Error(`slices of more bytes than their slice data buffer's ${b.data.length}`);
        let nal = b.data.subarray(off, off + size);
        if (nal.length > 3 && nal[0] === 0 && nal[1] === 0 && (nal[2] === 1 || nal[2] === 0 && nal[3] === 1)) nal = nal.subarray(nal[2] === 1 ? 3 : 4);
        out.push(nal);
      }
      params = null;
    }
  }
  return out;
}
function escapeRbsp(rbsp) {
  const out = [];
  let zeros = 0;
  for (const b of rbsp) {
    if (zeros >= 2 && b <= 3) {
      out.push(3);
      zeros = 0;
    }
    out.push(b);
    zeros = b === 0 ? zeros + 1 : 0;
  }
  if (zeros) out.push(3);
  return Uint8Array.from(out);
}
function hevcNal(type, rbsp) {
  const e = escapeRbsp(rbsp), out = new Uint8Array(2 + e.length);
  out[0] = type << 1;
  out[1] = 1;
  out.set(e, 2);
  return out;
}
function unescapeMap(nal, limit = Infinity) {
  const rbsp = [], at = [];
  let zeros = 0, i = 2;
  for (; i < nal.length && rbsp.length < limit; i++) {
    const b = nal[i];
    if (zeros >= 2 && b === 3) {
      zeros = 0;
      continue;
    }
    rbsp.push(b);
    at.push(i);
    zeros = b === 0 ? zeros + 1 : 0;
  }
  if (i < nal.length && zeros >= 2 && nal[i] === 3) i++;
  at.push(i);
  return { rbsp: Uint8Array.from(rbsp), at };
}
var SLICE_HEADER_MAX = 256 << 10;
function hevcLevel(w, h) {
  const ps = w * h;
  return ps <= 552960 ? 90 : ps <= 983040 ? 93 : ps <= 2228224 ? 120 : ps <= 8912896 ? 150 : 180;
}
var SUB_LAYERS = 7;
function profileTierLevel(w, level) {
  w.u(2, 0);
  w.u(1, 0);
  w.u(5, 1);
  w.u(32, 1610612736);
  w.u(1, 1);
  w.u(1, 0);
  w.u(1, 0);
  w.u(1, 1);
  w.u(32, 0);
  w.u(12, 0);
  w.u(8, level);
  for (let i = 0; i < SUB_LAYERS - 1; i++) w.u(2, 0);
  if (SUB_LAYERS > 1) for (let i = SUB_LAYERS - 1; i < 8; i++) w.u(2, 0);
}
function writeVps(s) {
  const w = new BitWriter();
  w.u(4, 0);
  w.u(1, 1);
  w.u(1, 1);
  w.u(6, 0);
  w.u(3, SUB_LAYERS - 1);
  w.u(1, 0);
  w.u(16, 65535);
  profileTierLevel(w, s.level);
  w.u(1, 0);
  w.ue(s.pp.maxDecPicBufferingMinus1);
  w.ue(Math.min(s.reorder, s.pp.maxDecPicBufferingMinus1));
  w.ue(0);
  w.u(6, 0);
  w.ue(0);
  w.u(1, 0);
  w.u(1, 0);
  w.trailing();
  return w.bytes();
}
function diagScan(blk) {
  const out = [];
  let x = 0, y = 0;
  while (out.length < blk * blk) {
    while (y >= 0) {
      if (x < blk && y < blk) out.push(y * blk + x);
      y--;
      x++;
    }
    y = x;
    x = 0;
  }
  return out;
}
var DIAG4 = diagScan(4);
var DIAG8 = diagScan(8);
function writeScalingListData(w, s) {
  for (let sizeId = 0; sizeId < 4; sizeId++)
    for (let matrixId = 0; matrixId < 6; matrixId += sizeId === 3 ? 3 : 1) {
      w.u(1, 1);
      const list = s.lists[sizeId][sizeId === 3 ? matrixId / 3 : matrixId], scan = sizeId === 0 ? DIAG4 : DIAG8;
      let next = 8;
      if (sizeId > 1) {
        const dc = sizeId === 2 ? s.dc16[matrixId] : s.dc32[matrixId / 3];
        w.se(dc - 8);
        next = dc;
      }
      for (const pos of scan) {
        const v = list[pos];
        w.se((v - next + 128 & 255) - 128);
        next = v;
      }
    }
}
function writeHevcSps(s) {
  const pp = s.pp, w = new BitWriter();
  w.u(4, 0);
  w.u(3, SUB_LAYERS - 1);
  w.u(1, 0);
  profileTierLevel(w, s.level);
  w.ue(0);
  w.ue(pp.chromaFormatIdc);
  if (pp.chromaFormatIdc === 3) w.u(1, pp.separateColourPlane ? 1 : 0);
  w.ue(pp.width);
  w.ue(pp.height);
  w.u(1, 0);
  w.ue(pp.bitDepthLuma - 8);
  w.ue(pp.bitDepthChroma - 8);
  w.ue(pp.log2MaxPocLsb - 4);
  w.u(1, 0);
  w.ue(pp.maxDecPicBufferingMinus1);
  w.ue(Math.min(s.reorder, pp.maxDecPicBufferingMinus1));
  w.ue(0);
  w.ue(pp.log2MinCb - 3);
  w.ue(pp.log2DiffMaxMinCb);
  w.ue(pp.log2MinTb - 2);
  w.ue(pp.log2DiffMaxMinTb);
  w.ue(pp.maxTransformHierarchyDepthInter);
  w.ue(pp.maxTransformHierarchyDepthIntra);
  w.u(1, pp.scalingList ? 1 : 0);
  if (pp.scalingList) w.u(1, 0);
  w.u(1, pp.amp ? 1 : 0);
  w.u(1, pp.sao ? 1 : 0);
  w.u(1, pp.pcm ? 1 : 0);
  if (pp.pcm) {
    w.u(4, pp.pcmBitDepthLuma - 1);
    w.u(4, pp.pcmBitDepthChroma - 1);
    w.ue(pp.log2MinPcm - 3);
    w.ue(pp.log2DiffMaxMinPcm);
    w.u(1, pp.pcmLoopFilterDisabled ? 1 : 0);
  }
  w.ue(0);
  w.u(1, pp.longTermRefs ? 1 : 0);
  if (pp.longTermRefs) w.ue(0);
  w.u(1, pp.temporalMvp ? 1 : 0);
  w.u(1, pp.strongIntraSmoothing ? 1 : 0);
  w.u(1, 0);
  w.u(1, 0);
  w.trailing();
  return w.bytes();
}
function writeHevcPps(pp, ppsId, scaling) {
  const w = new BitWriter(), b = (v) => w.u(1, v ? 1 : 0);
  w.ue(ppsId);
  w.ue(0);
  b(pp.dependentSlices);
  b(pp.outputFlagPresent);
  w.u(3, pp.numExtraSliceHeaderBits);
  b(pp.signDataHiding);
  b(pp.cabacInitPresent);
  w.ue(pp.numRefIdxL0Default - 1);
  w.ue(pp.numRefIdxL1Default - 1);
  w.se(pp.initQpMinus26);
  b(pp.constrainedIntraPred);
  b(pp.transformSkip);
  b(pp.cuQpDelta);
  if (pp.cuQpDelta) w.ue(pp.diffCuQpDeltaDepth);
  w.se(pp.cbQpOffset);
  w.se(pp.crQpOffset);
  b(pp.sliceChromaQpOffsets);
  b(pp.weightedPred);
  b(pp.weightedBipred);
  b(pp.transquantBypass);
  b(pp.tiles);
  b(pp.entropyCodingSync);
  if (pp.tiles) {
    w.ue(pp.tileColumns.length - 1);
    w.ue(pp.tileRows.length - 1);
    w.u(1, 0);
    for (const c of pp.tileColumns.slice(0, -1)) w.ue(c - 1);
    for (const r of pp.tileRows.slice(0, -1)) w.ue(r - 1);
    b(pp.loopFilterAcrossTiles);
  }
  b(pp.loopFilterAcrossSlices);
  w.u(1, 1);
  b(pp.deblockingOverride);
  b(pp.ppsDeblockingDisabled);
  if (!pp.ppsDeblockingDisabled) {
    w.se(pp.betaOffsetDiv2);
    w.se(pp.tcOffsetDiv2);
  }
  w.u(1, scaling ? 1 : 0);
  if (scaling) writeScalingListData(w, scaling);
  b(pp.listsModification);
  w.ue(pp.log2ParallelMergeLevelMinus2);
  b(pp.sliceHeaderExtension);
  w.u(1, 0);
  w.trailing();
  return w.bytes();
}
var ceilLog2 = (n) => n <= 1 ? 0 : 32 - Math.clz32(n - 1);
function parseHevcSliceHeader(nalType, rbsp, pp, numPicTotalCurr) {
  const r = new BitReader(rbsp);
  const irap = nalType >= 16 && nalType <= 23, idr = nalType === 19 || nalType === 20;
  const first = !!r.u(1);
  if (irap) r.u(1);
  const ppsId = r.ue();
  if (ppsId > 63) throw new Error(`a bad slice_pic_parameter_set_id ${ppsId}`);
  const ctb = 1 << pp.log2MinCb + pp.log2DiffMaxMinCb, ctbs = Math.ceil(pp.width / ctb) * Math.ceil(pp.height / ctb);
  let dependent = false;
  if (!first) {
    if (pp.dependentSlices) dependent = !!r.u(1);
    r.u(ceilLog2(ctbs));
  }
  const h = { nalType, temporalId: 0, first, ppsId, dependent, sliceType: -1, pocLsb: 0, rps: [0, 0], lt: [0, 0], ltPics: [], end: 0, dataStart: 0 };
  if (!dependent) {
    r.u(pp.numExtraSliceHeaderBits);
    h.sliceType = r.ue();
    if (h.sliceType > 2) throw new Error(`a bad slice_type ${h.sliceType}`);
    if (pp.outputFlagPresent) r.u(1);
    if (pp.separateColourPlane) r.u(2);
    let temporalMvp = false;
    if (!idr) {
      h.pocLsb = r.u(pp.log2MaxPocLsb);
      const at = r.pos;
      const spsFlag = r.u(1);
      if (!spsFlag) {
        if (pp.stRpsBits <= 0 && pp.numShortTermRefPicSets > 0) throw new Error("a slice's own reference picture set with no st_rps_bits from VA");
        if (pp.numShortTermRefPicSets === 0) skipStRps(r);
        else r.skip(pp.stRpsBits);
      } else if (pp.numShortTermRefPicSets > 1) r.u(ceilLog2(pp.numShortTermRefPicSets));
      h.rps = [at, r.pos];
      const lt0 = r.pos;
      if (pp.longTermRefs) {
        const numSps = pp.numLongTermRefPicsSps > 0 ? r.ue() : 0;
        if (numSps) throw new Error("long-term pictures named by the SPS's candidates are not supported");
        const n = r.ue();
        if (n > 32) throw new Error(`a bad num_long_term_pics ${n}`);
        for (let i = 0; i < n; i++) {
          const pocLsb = r.u(pp.log2MaxPocLsb), used = !!r.u(1), msbPresent = !!r.u(1);
          h.ltPics.push({ pocLsb, used, msbPresent, msbCycle: msbPresent ? r.ue() : 0 });
        }
      }
      h.lt = [lt0, r.pos];
      if (pp.temporalMvp) temporalMvp = !!r.u(1);
    }
    let saoLuma = false, saoChroma = false;
    if (pp.sao) {
      saoLuma = !!r.u(1);
      if (pp.chromaFormatIdc !== 0) saoChroma = !!r.u(1);
    }
    let l0 = 0, l1 = 0;
    if (h.sliceType !== 2) {
      l0 = pp.numRefIdxL0Default;
      l1 = h.sliceType === 0 ? pp.numRefIdxL1Default : 0;
      if (r.u(1)) {
        l0 = r.ue() + 1;
        if (h.sliceType === 0) l1 = r.ue() + 1;
        if (l0 > 16 || l1 > 16) throw new Error(`a bad num_ref_idx_active_minus1 (${l0 - 1}, ${l1 - 1})`);
      }
      if (pp.listsModification && numPicTotalCurr > 1) {
        const bits = ceilLog2(numPicTotalCurr);
        if (r.u(1)) for (let i = 0; i < l0; i++) r.u(bits);
        if (h.sliceType === 0 && r.u(1)) for (let i = 0; i < l1; i++) r.u(bits);
      }
      if (h.sliceType === 0) r.u(1);
      if (pp.cabacInitPresent) r.u(1);
      if (temporalMvp) {
        let fromL0 = true;
        if (h.sliceType === 0) fromL0 = !!r.u(1);
        if (fromL0 && l0 > 1 || !fromL0 && l1 > 1) r.ue();
      }
      if (pp.weightedPred && h.sliceType === 1 || pp.weightedBipred && h.sliceType === 0) {
        r.ue();
        if (pp.chromaFormatIdc !== 0) r.se();
        for (const n of h.sliceType === 0 ? [l0, l1] : [l0]) {
          const luma = [], chroma = [];
          for (let i = 0; i < n; i++) luma.push(r.u(1));
          if (pp.chromaFormatIdc !== 0) for (let i = 0; i < n; i++) chroma.push(r.u(1));
          for (let i = 0; i < n; i++) {
            if (luma[i]) r.se(), r.se();
            if (chroma[i]) for (let j = 0; j < 2; j++) r.se(), r.se();
          }
        }
      }
      r.ue();
    }
    r.se();
    if (pp.sliceChromaQpOffsets) r.se(), r.se();
    let dbfOverride = false, dbfDisabled = pp.ppsDeblockingDisabled;
    if (pp.deblockingOverride) dbfOverride = !!r.u(1);
    if (dbfOverride) {
      dbfDisabled = !!r.u(1);
      if (!dbfDisabled) r.se(), r.se();
    }
    if (pp.loopFilterAcrossSlices && (saoLuma || saoChroma || !dbfDisabled)) r.u(1);
  }
  if (pp.tiles || pp.entropyCodingSync) {
    const n = r.ue();
    if (n) {
      const len = r.ue() + 1;
      if (len > 32) throw new Error(`a bad offset_len_minus1 ${len - 1}`);
      r.skip(n * len);
    }
  }
  if (pp.sliceHeaderExtension) {
    r.skip(8 * r.ue());
  }
  h.end = r.pos;
  if (!r.bit()) throw new Error("a slice header that does not end in byte_alignment()");
  r.align();
  h.dataStart = r.pos >> 3;
  return h;
}
function skipStRps(r) {
  const neg = r.ue(), pos = r.ue();
  if (neg > 16 || pos > 16) throw new Error(`a bad short-term reference picture set (${neg} negative, ${pos} positive pictures)`);
  for (let i = 0; i < neg + pos; i++) r.ue(), r.u(1);
}
function copyBits(w, src, from, to) {
  for (let i = from; i < to; i++) w.bit(src[i >> 3] >> 7 - (i & 7) & 1);
}
function hevcRps(pp) {
  const st = pp.refs.filter((r) => !(r.flags & LONG_TERM));
  const neg = st.filter((r) => r.poc < pp.poc).sort((a, b) => b.poc - a.poc).map((r) => ({ poc: r.poc, used: !!(r.flags & ST_CURR_BEFORE) }));
  const pos = st.filter((r) => r.poc > pp.poc).sort((a, b) => a.poc - b.poc).map((r) => ({ poc: r.poc, used: !!(r.flags & ST_CURR_AFTER) }));
  const usedCount = pp.refs.filter((r) => r.flags & (ST_CURR_BEFORE | ST_CURR_AFTER | LT_CURR)).length;
  return { neg, pos, usedCount };
}
function rewriteHevcSlice(nal, pp) {
  if (nal.length < 3 || nal[0] & 128) throw new Error("not a NAL unit (forbidden_zero_bit)");
  const nalType = nal[0] >> 1 & 63, layer = (nal[0] & 1) << 5 | nal[1] >> 3, tid = (nal[1] & 7) - 1;
  if (nalType > 21) throw new Error(`NAL unit type ${nalType} is not a slice`);
  if (layer) throw new Error("layered (multi-layer) streams are not supported");
  const rps = hevcRps(pp);
  const { rbsp, at } = unescapeMap(nal, SLICE_HEADER_MAX);
  const h = parseHevcSliceHeader(nalType, rbsp, pp, rps.usedCount);
  h.temporalId = tid;
  if (h.dependent || h.rps[1] === 0) return { nal, header: h };
  const w = new BitWriter();
  copyBits(w, rbsp, 0, h.rps[0]);
  w.u(1, 0);
  w.ue(rps.neg.length);
  w.ue(rps.pos.length);
  let prev = pp.poc;
  for (const p of rps.neg) w.ue(prev - p.poc - 1), w.u(1, p.used ? 1 : 0), prev = p.poc;
  prev = pp.poc;
  for (const p of rps.pos) w.ue(p.poc - prev - 1), w.u(1, p.used ? 1 : 0), prev = p.poc;
  if (pp.longTermRefs) {
    w.ue(h.ltPics.length);
    for (const l of h.ltPics) {
      w.u(pp.log2MaxPocLsb, l.pocLsb);
      w.u(1, l.used ? 1 : 0);
      w.u(1, l.msbPresent ? 1 : 0);
      if (l.msbPresent) w.ue(l.msbCycle);
    }
  }
  const usedLt = h.ltPics.filter((l) => l.used).length, usedSt = [...rps.neg, ...rps.pos].filter((p) => p.used).length;
  if (usedLt + usedSt !== rps.usedCount) throw new Error(`the slice's pictures in use (${usedSt} short-term, ${usedLt} long-term) and VA's (${rps.usedCount}) differ`);
  copyBits(w, rbsp, h.lt[1], h.end);
  w.u(1, 1);
  w.align();
  const head = escapeRbsp(w.bytes()), data = nal.subarray(at[h.dataStart]);
  const out = new Uint8Array(2 + head.length + data.length);
  out.set(nal.subarray(0, 2));
  out.set(head, 2);
  out.set(data, 2 + head.length);
  return { nal: out, header: h };
}
var START2 = new Uint8Array([0, 0, 0, 1]);
function annexB2(units) {
  let n = 0;
  for (const u of units) n += 4 + u.length;
  const out = new Uint8Array(n);
  n = 0;
  for (const u of units) out.set(START2, n), out.set(u, n + 4), n += 4 + u.length;
  return out;
}
function hevcCodecString(level) {
  return `hev1.1.6.L${level}.90`;
}
function hevcAdapter(log, holdExtra = 0) {
  let reorder = 0, raises = 0;
  let period = [];
  let periodIndex = 0;
  let config = null;
  let lastKey = "";
  const mode = "conservative";
  return {
    config: () => config,
    mode: () => mode,
    state: () => ({ reorder, raises }),
    info: () => ({ reorder, raises }),
    picture(p) {
      const pb = p.bufs.find((b) => b.type === VA_BUF.picture);
      if (!pb) throw new Error("no picture parameters");
      const pp = parseVaHevcPicParams(pb.data);
      if (pp.chromaFormatIdc !== 1) throw new Error(`chroma_format_idc ${pp.chromaFormatIdc} (only 4:2:0 is supported)`);
      if (pp.bitDepthLuma !== 8 || pp.bitDepthChroma !== 8) throw new Error(`a bit depth of ${pp.bitDepthLuma}/${pp.bitDepthChroma} (only 8 is supported)`);
      const iq = p.bufs.find((b) => b.type === VA_BUF.iqMatrix);
      const scaling = pp.scalingList ? parseVaHevcIq(iq?.data ?? new Uint8Array(VA_HEVC_IQ_USED).fill(16)) : null;
      const slices = vaHevcSlices(p);
      if (!slices.length) throw new Error("no slices");
      const written = slices.map((n) => rewriteHevcSlice(n, pp));
      const first = written[0].header;
      if (!first.first) throw new Error("the picture's first slice is not first_slice_segment_in_pic");
      if (written.some((s) => s.header.ppsId !== first.ppsId)) throw new Error("slices of one picture with different PPS ids");
      const idr = first.nalType === 19 || first.nalType === 20;
      const bla = first.nalType >= 16 && first.nalType <= 18;
      const key = idr || bla || !config;
      if (idr || bla) periodIndex++, period = [];
      period.push({ poc: pp.poc });
      let need = 0;
      for (const q of period) if (q.poc > pp.poc) need++;
      let restart = false;
      if (need > reorder) {
        log?.(`[host] va: HEVC: sps_max_num_reorder_pics ${reorder} -> ${need} (picture POC ${pp.poc} would have come out late); the decoder is made again with the stream since the IDR`);
        reorder = need;
        raises++;
        restart = !key;
      }
      const level = hevcLevel(pp.width, pp.height);
      const ppsNal = hevcNal(34, writeHevcPps(pp, first.ppsId, scaling));
      const nals = written.map((s) => s.nal);
      const build = () => {
        const seq = { pp, level, reorder: Math.min(pp.maxDecPicBufferingMinus1, reorder + holdExtra), scaling };
        return annexB2([hevcNal(32, writeVps(seq)), hevcNal(33, writeHevcSps(seq)), ppsNal, ...nals]);
      };
      config = { codec: hevcCodecString(level) };
      const cfgKey = `${config.codec} ${pp.width}x${pp.height}`;
      const reconfigure = key && lastKey !== "" && lastKey !== cfgKey;
      if (key) lastKey = cfgKey;
      const order = periodIndex * 2 ** 24 + Math.max(-(2 ** 23), Math.min(2 ** 23 - 1, pp.poc)) + 2 ** 23;
      const data = build();
      for (let i = nals.length - 1, at = data.length; i >= 0; i--) nals[i] = data.subarray(at - nals[i].length, at), at -= nals[i].length + 4;
      return [{ data, key, output: true, order, remake: build, ...reconfigure ? { reconfigure } : {}, ...restart ? { restart } : {} }];
    }
  };
}

// src/va-vp9.ts
function vp9Frames(p) {
  const parts = [];
  const m = p.length ? p[p.length - 1] : 0;
  if ((m & 224) === 192) {
    const frames = (m & 7) + 1, mag = (m >> 3 & 3) + 1, idx = 2 + mag * frames;
    if (p.length >= idx && p[p.length - idx] === m) {
      let off = 0, q = p.length - idx + 1;
      for (let i = 0; i < frames; i++) {
        let size = 0;
        for (let j = 0; j < mag; j++) size += p[q++] * 2 ** (8 * j);
        parts.push(p.subarray(off, off + size));
        off += size;
      }
      if (off > p.length - idx) parts.length = 0;
    }
  }
  if (!parts.length) parts.push(p);
  return parts.map(vp9Header);
}
function vp9Header(p) {
  let pos = 0;
  const rb = (k) => {
    if (pos + k > p.length * 8) throw new Error(`a VP9 frame header cut short (${p.length} bytes)`);
    let v = 0;
    while (k--) {
      v = v * 2 + (p[pos >> 3] >> 7 - (pos & 7) & 1);
      pos++;
    }
    return v;
  };
  const sync = () => {
    if (rb(24) !== 4817730) throw new Error("not a VP9 frame (bad frame_sync_code)");
  };
  if (rb(2) !== 2) throw new Error("not a VP9 frame (frame_marker is not 2)");
  let profile = rb(1);
  profile |= rb(1) << 1;
  if (profile === 3 && rb(1)) throw new Error("not a VP9 frame (reserved bit set)");
  const f = { profile, showExisting: false, idx: 0, key: false, show: false, refresh: 0 };
  if (rb(1)) {
    f.showExisting = true;
    f.idx = rb(3);
    f.show = true;
    return f;
  }
  f.key = rb(1) === 0;
  f.show = rb(1) === 1;
  const errorRes = rb(1);
  if (f.key) {
    sync();
    f.refresh = 255;
    return f;
  }
  const intraOnly = f.show ? 0 : rb(1);
  if (!errorRes) rb(2);
  if (intraOnly) {
    sync();
    if (profile > 0) {
      if (profile >= 2) rb(1);
      const cs = rb(3);
      if (cs !== 7) {
        rb(1);
        if (profile === 1 || profile === 3) rb(3);
      } else if (profile === 1 || profile === 3) rb(1);
    }
  }
  f.refresh = rb(8);
  return f;
}
function showExistingChunk(profile, idx) {
  return new Uint8Array([128 | (profile & 1) << 5 | profile >> 1 << 4 | 8 | idx & 7]);
}
function vp9Adapter(profile, conservative = false) {
  let mode = conservative ? "conservative" : "model";
  let keyed = false;
  return {
    config: () => ({ codec: `vp09.0${profile}.51.08` }),
    mode: () => mode,
    conservative() {
      mode = "conservative";
      return false;
    },
    filler: () => keyed && profile <= 2 ? { data: showExistingChunk(profile, 0), key: false, output: false, added: true } : null,
    picture(p) {
      const data = concat(sliceRanges(p));
      if (!data.length) throw new Error("no slice data");
      const frames = vp9Frames(data);
      const key = frames[0].key;
      keyed ||= key;
      if (frames.some((f) => f.show)) return [{ data, key, output: true }];
      const last = frames[frames.length - 1];
      const slot = last.refresh ? 31 - Math.clz32(last.refresh & -last.refresh) : -1;
      if (slot < 0 || profile > 2) return [{ data, key, output: false }];
      return [{ data, key, output: false }, { data: showExistingChunk(profile, slot), key: false, output: true, added: true }];
    }
  };
}

// src/va.ts
var VA_PORT = 1024;
var VERSION = 5;
var MAX_FRAME = 64 << 20;
var HISTORY_MAX = 64 << 20;
var HELD_MS = 100;
var MODEL_HOLD = [250, 2e3, 500];
var CONSERVATIVE_HOLD = [10, 1e3, 100];
var FILLER_STREAK = 4;
var PROBE_EVERY = 32;
var FILLERS_MAX = 8;
var CLOSED_KEPT2 = 8;
var HOLD_MAX = 4;
function webCodecs() {
  const g = globalThis;
  return g.VideoDecoder && g.EncodedVideoChunk ? g : void 0;
}
var why = (e) => e?.message ?? String(e);
var CODECS = [
  { profile: "vp9.0", probe: "vp09.00.51.08", label: "VP9 profile 0", create: (i) => vp9Adapter(0, i.conservative) },
  // H.264 (va-h264.ts): access units with an SPS and a PPS made from VA's parameters
  { profile: "h264.cb", probe: "avc1.42C033", label: "H.264 Constrained Baseline", create: (i) => h264Adapter("cb", i.log, i.conservative ? "conservative" : "model", i.holdExtra) },
  { profile: "h264.main", probe: "avc1.4D4033", label: "H.264 Main", create: (i) => h264Adapter("main", i.log, i.conservative ? "conservative" : "model", i.holdExtra) },
  { profile: "h264.high", probe: "avc1.640033", label: "H.264 High", create: (i) => h264Adapter("high", i.log, i.conservative ? "conservative" : "model", i.holdExtra) },
  // AV1 (va-av1.ts): temporal units with a sequence header and frame headers made from VA's parameters
  { profile: "av1.0", probe: "av01.0.08M.08", label: "AV1 Main", create: (i) => av1Adapter(i.width, i.height, i.log, i.conservative) },
  // HEVC (va-hevc.ts): access units with a VPS, an SPS and a PPS made from VA's parameters, slice headers written again; conservative only
  { profile: "hevc.main", probe: "hev1.1.6.L120.90", label: "HEVC Main", create: (i) => hevcAdapter(i.log, i.holdExtra) }
];
function nv12Layout(w, h) {
  const pitch = w + 63 & ~63;
  return { pitch, offsets: [0, pitch * h], size: pitch * h + pitch * (h + 1 >> 1) };
}
var warnedFormat = "";
async function frameToNv12(frame, log) {
  try {
    const r = frame.visibleRect ?? { x: 0, y: 0, width: frame.displayWidth, height: frame.displayHeight };
    const w = r.width, h = r.height, ch = h + 1 >> 1, cw = w + 1 >> 1;
    const { pitch, offsets, size } = nv12Layout(w, h);
    const fmt = frame.format;
    if (fmt === "NV12") {
      const data2 = new Uint8Array(size);
      await frame.copyTo(data2, { layout: [{ offset: 0, stride: pitch }, { offset: offsets[1], stride: pitch }] });
      return { data: data2, width: w, height: h };
    }
    if (fmt === "I420" || fmt === "I420A") {
      const u0 = size, v0 = size + cw * ch;
      const buf = new Uint8Array(v0 + cw * ch + (fmt === "I420A" ? w * h : 0));
      const layout = [{ offset: 0, stride: pitch }, { offset: u0, stride: cw }, { offset: v0, stride: cw }];
      if (fmt === "I420A") layout.push({ offset: v0 + cw * ch, stride: w });
      await frame.copyTo(buf, { layout });
      for (let y = 0; y < ch; y++) {
        let o = offsets[1] + y * pitch, u = u0 + y * cw, v = v0 + y * cw;
        for (let x = 0; x < cw; x++) {
          buf[o++] = buf[u++];
          buf[o++] = buf[v++];
        }
      }
      return { data: buf.subarray(0, size), width: w, height: h };
    }
    if (warnedFormat !== String(fmt)) {
      warnedFormat = String(fmt);
      log?.(`[host] va: decoder output in format ${fmt}: converted through RGBA (slower, not exact)`);
    }
    const rgba = new Uint8Array(w * h * 4);
    let copied = false;
    if (fmt !== null) {
      try {
        await frame.copyTo(rgba, { format: "RGBA" });
        copied = true;
      } catch (e) {
        if (typeof OffscreenCanvas === "undefined") throw e;
      }
    }
    if (!copied) {
      const cx = typeof OffscreenCanvas === "undefined" ? null : new OffscreenCanvas(w, h).getContext("2d", { willReadFrequently: true });
      if (!cx) throw new Error(`a frame of format ${fmt}, which copyTo() refuses, and no 2D canvas to draw it`);
      cx.drawImage(frame, 0, 0, w, h);
      rgba.set(cx.getImageData(0, 0, w, h).data);
    }
    const m = frame.colorSpace?.matrix;
    const [kr, kb] = m === "bt709" ? [0.2126, 0.0722] : [0.299, 0.114];
    const kg = 1 - kr - kb, ky = 219 / 255 * 256, kc = 224 / 255 * 256;
    const yr = Math.round(kr * ky), yg = Math.round(kg * ky), yb = Math.round(kb * ky);
    const ur = Math.round(-kr / (2 * (1 - kb)) * kc), ug = Math.round(-kg / (2 * (1 - kb)) * kc), ub = Math.round(0.5 * kc);
    const vg = Math.round(-kg / (2 * (1 - kr)) * kc), vb = Math.round(-kb / (2 * (1 - kr)) * kc);
    const data = new Uint8Array(size);
    for (let y = 0; y < h; y++)
      for (let x = 0; x < w; x++) {
        const i = (y * w + x) * 4;
        data[y * pitch + x] = (yr * rgba[i] + yg * rgba[i + 1] + yb * rgba[i + 2] + 128 >> 8) + 16;
      }
    for (let y = 0; y < ch; y++)
      for (let x = 0; x < cw; x++) {
        const i = (Math.min(2 * y, h - 1) * w + Math.min(2 * x, w - 1)) * 4, o = offsets[1] + y * pitch + 2 * x;
        const R = rgba[i], G = rgba[i + 1], B = rgba[i + 2];
        data[o] = (ur * R + ug * G + ub * B + 128 >> 8) + 128;
        data[o + 1] = (ub * R + vg * G + vb * B + 128 >> 8) + 128;
      }
    return { data, width: w, height: h };
  } finally {
    frame.close();
  }
}
function flatNv12(w, h, y) {
  const { offsets, size } = nv12Layout(w, h), out = new Uint8Array(size);
  out.fill(y, 0, offsets[1]);
  out.fill(128, offsets[1]);
  return out;
}
function nv12ToBgrx(nv12, w, h, pitch, uvOff, dst, dw, dh, conv) {
  const [kr, kb] = conv.bt601 ? [0.299, 0.114] : [0.2126, 0.0722], kg = 1 - kr - kb;
  const ys = conv.inFull ? 1 : 255 / 219, yo = conv.inFull ? 0 : 16, cs = conv.inFull ? 1 : 255 / 224;
  const os = conv.outFull ? 1 : 219 / 255, oo = (conv.outFull ? 0 : 16) * 65536 + 32768;
  const Y = new Int32Array(256), RV = new Int32Array(256), GU = new Int32Array(256), GV = new Int32Array(256), BU = new Int32Array(256);
  for (let i = 0; i < 256; i++) {
    const c = (i - 128) * cs * os * 65536;
    Y[i] = Math.round((i - yo) * ys * os * 65536) + oo;
    RV[i] = Math.round(c * 2 * (1 - kr));
    GU[i] = Math.round(c * 2 * (1 - kb) * kb / kg);
    GV[i] = Math.round(c * 2 * (1 - kr) * kr / kg);
    BU[i] = Math.round(c * 2 * (1 - kb));
  }
  const sat = (v) => v < 0 ? 0 : v > 16777215 ? 255 : v >> 16;
  const black = sat(Y[conv.inFull ? 0 : 16]);
  for (let y = 0; y < dh; y++) {
    let o = y * dw * 4;
    const rows = y < h, cw = rows ? Math.min(w, dw) : 0;
    const yl = y * pitch, cl = uvOff + (y >> 1) * pitch;
    for (let x = 0; x < cw; x++, o += 4) {
      const yy = Y[nv12[yl + x]], ci = cl + (x & ~1), u = nv12[ci], v = nv12[ci + 1];
      dst[o] = sat(yy + BU[u]);
      dst[o + 1] = sat(yy - GU[u] - GV[v]);
      dst[o + 2] = sat(yy + RV[v]);
      dst[o + 3] = 255;
    }
    for (let x = cw; x < dw; x++, o += 4) {
      dst[o] = dst[o + 1] = dst[o + 2] = black;
      dst[o + 3] = 255;
    }
  }
}
function frameConversion(f) {
  const m = f.colorSpace?.matrix ?? null;
  const bt601 = m === null || m === "smpte170m" || m === "bt470bg" ? true : m === "bt709" ? false : null;
  return bt601 === null ? null : { bt601, full: f.colorSpace?.fullRange === true };
}
var convName = (c) => `${c.bt601 ? "BT.601" : "BT.709"} ${c.full ? "full" : "limited"}`;
var now2 = () => globalThis.performance?.now() ?? Date.now();
var VaSession = class {
  #wc;
  #send;
  #probe;
  #opts;
  #stats;
  #shared;
  #log;
  #parts = [];
  #have = 0;
  #chain = Promise.resolve();
  #ctxs = /* @__PURE__ */ new Map();
  #pics = /* @__PURE__ */ new Map();
  /** surface id -> its picture now */
  #surfaces = /* @__PURE__ */ new Map();
  /**
   * Pictures whose surface was rendered again (or freed) while they were
   * pending but that write another surface too (Picture.also): their output
   * still completes that one. (ffmpeg's AV1 with film grain gives the
   * reference surface of a picture nothing refers to back to its pool at
   * once, and the next picture may decode into it.)
   */
  #orphans = /* @__PURE__ */ new Map();
  /** surface id -> its exported resources, filled at each of its pictures' completion */
  #bound = /* @__PURE__ */ new Map();
  #uploadWarned = false;
  /** decoder outputs held uncopied, oldest first */
  #held = [];
  /** a readback came for a picture whose frame the GPU took: from then on such frames are copied to NV12 too */
  #keepNv12 = false;
  #cpuWhy = /* @__PURE__ */ new Set();
  #vppAsked = "";
  #closed = false;
  /** test hooks (VaHost.inject): each after every `every` pictures, `left` times */
  #injections = [];
  /** the encode contexts (va-enc.ts), where there is a VideoEncoder */
  #enc = null;
  constructor(wc, send, probe, opts, shared, log) {
    this.#wc = wc;
    this.#send = send;
    this.#probe = probe;
    this.#opts = opts;
    this.#shared = shared;
    this.#stats = shared.stats;
    this.#log = log;
    const ewc = encWebCodecs();
    if (ewc)
      this.#enc = new VaEncoders({
        wc: ewc,
        out: (o, b) => this.#out(o, b),
        log,
        stats: shared.stats.encode,
        open: shared.encOpen,
        closed: shared.encClosed,
        hardwareAcceleration: opts.hardwareAcceleration ?? "no-preference",
        verbose: opts.log ?? true,
        support: async () => {
          const st = await this.#probe();
          return { profiles: st.encode, modes: st.encodeModes, support: {} };
        },
        source: (pic, surface, use) => this.#encSource(pic, surface, use),
        camera: shared.camera && opts.camera !== false ? (id, w, h) => shared.camera.take(id, w, h) : void 0
      });
  }
  /** The driver's bytes. Throws for a stream that cannot go on (a bad or too large frame): the caller ends it. */
  feed(bytes) {
    this.#parts.push(bytes);
    this.#have += bytes.length;
    while (this.#have >= 8) {
      const head = this.#take(8, false);
      const dv = new DataView(head.buffer, head.byteOffset, 8);
      const total = dv.getUint32(0, true), jl = dv.getUint32(4, true), pad = 4 - (jl & 3) & 3;
      if (jl + pad > total || total > MAX_FRAME) throw new Error(`a bad frame (${total} bytes, JSON ${jl}; at most ${MAX_FRAME})`);
      if (this.#have < 8 + total) break;
      this.#take(8, true);
      const f = this.#take(total, true);
      const msg = JSON.parse(new TextDecoder().decode(f.subarray(0, jl)));
      if (!msg || typeof msg !== "object") throw new Error("a frame that is not a JSON object");
      const bin = f.subarray(jl + pad);
      this.#chain = this.#chain.then(() => this.#handle(msg, bin)).catch((e) => {
        this.#log(`[host] va: ${msg.op}: ${why(e)}`);
        const p = msg.op === "dec" ? this.#pics.get(msg.pic) : void 0;
        if (p) this.#finish(p, "error", why(e));
      });
    }
  }
  /** n bytes from the front of the parts, copied only when they span parts; consume or peek. */
  #take(n, consume) {
    const first = this.#parts[0];
    let out;
    if (first.length >= n) out = first.subarray(0, n);
    else {
      out = new Uint8Array(n);
      let o = 0;
      for (const p of this.#parts) {
        const k = Math.min(p.length, n - o);
        out.set(p.subarray(0, k), o);
        if ((o += k) === n) break;
      }
    }
    if (consume) {
      let left = n;
      while (left) {
        const p = this.#parts[0];
        if (p.length > left) {
          this.#parts[0] = p.subarray(left);
          left = 0;
        } else {
          this.#parts.shift();
          left -= p.length;
        }
      }
      this.#have -= n;
    }
    return out;
  }
  /** The host ends the stream: the driver's last frame says why. */
  lost(reason) {
    this.#out({ lost: reason });
  }
  close() {
    this.#closed = true;
    this.#enc?.close();
    for (const h of [...this.#held]) this.#drop(h);
    for (const c of this.#ctxs.values()) this.#freeCtx(c, "the link closed");
    this.#ctxs.clear();
    for (const p of this.#pics.values()) this.#finish(p, "error", "the link closed");
    this.#pics.clear();
    this.#surfaces.clear();
    this.#stats.exported -= this.#bound.size;
    this.#bound.clear();
  }
  #out(obj, bin) {
    if (this.#closed) return;
    const json = new TextEncoder().encode(JSON.stringify(obj));
    const pad = 4 - (json.length & 3) & 3, binlen = bin?.length ?? 0;
    const out = new Uint8Array(8 + json.length + pad + binlen);
    const dv = new DataView(out.buffer);
    dv.setUint32(0, json.length + pad + binlen, true);
    dv.setUint32(4, json.length, true);
    out.set(json, 8);
    if (bin) out.set(bin, 8 + json.length + pad);
    this.#send(out);
  }
  #reply(r, obj, bin) {
    if (typeof r === "number" && r > 0) this.#out({ ...obj, r }, bin);
  }
  async #handle(m, bin) {
    switch (m.op) {
      case "hello": {
        if (m.version !== VERSION) return this.#reply(m.r, { err: `the host speaks protocol version ${VERSION}, the driver ${m.version}` });
        const st = await this.#probe();
        if (st.state === "failed") return this.#reply(m.r, { err: st.error ?? "no decoder" });
        return this.#reply(m.r, {
          version: VERSION,
          vendor: st.hardware ? "hardware offered" : "software",
          profiles: st.profiles,
          maxWidth: this.#maxW,
          maxHeight: this.#maxH,
          export: !!this.#shared.gpu,
          put: !!this.#shared.gpu,
          encode: this.#enc ? st.encodeModes : {},
          camera: !!(this.#enc && this.#shared.camera && this.#opts.camera !== false)
        });
      }
      case "ctx":
        if (m.entry === "enc") return this.#reply(m.r, this.#enc ? await this.#enc.ctx(m) : { err: "no VideoEncoder on this host" });
        return this.#reply(m.r, await this.#newCtx(m));
      case "ctx_free": {
        if (this.#enc?.free(m.id)) return;
        const c = this.#ctxs.get(m.id);
        this.#ctxs.delete(m.id);
        if (c) this.#retireCtx(c);
        return;
      }
      case "dec":
        return this.#decode(m, bin);
      case "enc": {
        let refused;
        try {
          if (!this.#enc) throw new Error("no VideoEncoder on this host");
          refused = this.#enc.enc(m, bin);
        } catch (e) {
          this.#out({ ev: "coded", pic: Number(m.pic), err: why(e) });
          this.#log(`[host] va: enc: ${why(e)}`);
        }
        return this.#reply(m.r, refused ? { err: refused } : {});
      }
      case "wait": {
        const w = this.#pics.get(m.pic);
        const p = w?.from !== void 0 && w.state === "pending" ? this.#pic(w.from) : w;
        const c = p && this.#ctxs.get(p.ctx);
        if (p?.state === "pending" && c) {
          p.waited = true;
          if (this.#isParked(c, p)) this.#unpark(c);
          if (c.adapter.mode() === "conservative" && c.fillerStreak >= FILLER_STREAK && ++c.waits % PROBE_EVERY && c.decoder && !c.stale && this.#push(c, false)) return;
          if (c.fillerStreak >= FILLER_STREAK && c.waits % PROBE_EVERY === 0) c.fillerStreak = 0;
          this.#progress(c);
        }
        return;
      }
      case "get":
        void this.#get(m);
        return;
      case "surf_free":
        this.#enc?.surfFree(Array.isArray(m.surfaces) ? m.surfaces.map(Number) : []);
        for (const id of Array.isArray(m.surfaces) ? m.surfaces : []) {
          const pic = this.#surfaces.get(id);
          this.#surfaces.delete(id);
          if (pic !== void 0) this.#forget(pic);
          if (this.#bound.delete(id)) this.#stats.exported--;
        }
        return;
      case "export":
        return this.#reply(m.r, await this.#export(m));
      case "put":
        return this.#reply(m.r, this.#put(m, bin));
      case "vpp":
        return this.#vpp(m);
      default:
        this.#reply(m.r, { err: `${m.op === "release" ? "not implemented" : "unknown op"}: ${m.op}` });
    }
  }
  get #maxW() {
    return this.#big ? 4096 : 1920;
  }
  get #maxH() {
    return this.#big ? 4096 : 1088;
  }
  #big = true;
  async #newCtx(m) {
    const kind = CODECS.find((k) => k.profile === m.profile);
    if (!kind || !(await this.#probe()).profiles.includes(kind.profile)) return { err: `profile ${m.profile} is not offered` };
    const w = Number(m.width), h = Number(m.height);
    if (!(w > 0 && h > 0 && w <= 16384 && h <= 16384)) return { err: `a bad size ${m.width}x${m.height}` };
    const learned = this.#shared.learned.has(kind.profile);
    const conservative = this.#opts.mode === "conservative" || learned;
    let adapter;
    try {
      adapter = kind.create({ width: w, height: h, log: this.#log, conservative, holdExtra: this.#opts.holdExtra ?? 0 });
    } catch (e) {
      return { err: `${kind.label}: ${why(e)}` };
    }
    const base = this.#opts.hardwareAcceleration ?? "no-preference";
    const ladder = [];
    for (const hw of base === "prefer-software" ? [base] : [base, "prefer-software"])
      for (let v = 0; v < (adapter.variants ?? 1); v++) {
        const cfg = { ...adapter.probe?.(v) ?? { codec: kind.probe }, codedWidth: w, codedHeight: h, optimizeForLatency: true, hardwareAcceleration: hw };
        if ((await this.#wc.VideoDecoder.isConfigSupported(cfg).catch(() => ({ supported: false }))).supported) ladder.push({ hw, variant: v });
      }
    if (!ladder.length) return { err: `VideoDecoder.isConfigSupported(${kind.probe}, ${w}x${h}) said no` };
    adapter.variant?.(ladder[0].variant);
    const info = {
      id: m.id,
      profile: kind.profile,
      width: w,
      height: h,
      codec: null,
      description: false,
      hardwareAcceleration: ladder[0].hw,
      decoder: this.#kindOf(kind.profile, ladder[0].hw),
      format: null,
      mode: adapter.mode(),
      modeWhy: adapter.mode() === "conservative" ? this.#opts.mode === "conservative" ? "VaOptions.mode" : learned ? "an earlier context's decoder disagreed with the model" : "the codec has no model" : null,
      open: true,
      pictures: 0,
      frames: 0,
      failed: 0,
      restarts: 0,
      replays: 0,
      holdFires: 0,
      fillers: 0,
      flushes: 0,
      dropped: 0,
      early: 0,
      fallbacks: 0,
      latencyMs: 0,
      colorSpace: null,
      adapter: adapter.info?.() ?? {}
    };
    const c = {
      id: m.id,
      kind,
      adapter,
      width: w,
      height: h,
      config: null,
      historyConfig: null,
      decoder: null,
      stale: false,
      seq: 0,
      pending: /* @__PURE__ */ new Map(),
      tsSeq: /* @__PURE__ */ new Map(),
      history: null,
      historyBytes: 0,
      keyAt: 0,
      histBase: 0,
      lastOut: 0,
      failPos: -1,
      retry: null,
      retryNext: false,
      timer: null,
      lastGood: null,
      ladder,
      rung: 0,
      everOutput: false,
      lastInput: 0,
      sinceInput: false,
      latency: 0,
      colour: null,
      lastFiller: 0,
      flushing: null,
      fillerGiven: 0,
      fillerDepth: 1,
      fillerMisses: 0,
      fillerTs: 0,
      fillerStreak: 0,
      waits: 0,
      parked: null,
      info
    };
    const old = this.#ctxs.get(m.id);
    if (old) this.#freeCtx(old, "its context was replaced");
    this.#ctxs.set(m.id, c);
    this.#shared.open.add(info);
    return {};
  }
  /** What decodes, as far as WebCodecs tells (VaContextStats.decoder). */
  #kindOf(profile, hw) {
    if (hw === "prefer-hardware") return "hardware";
    if (hw === "prefer-software") return "software";
    const s = this.#shared.support[profile];
    return s?.hardware && !s.software ? "hardware" : s && !s.hardware && s.software ? "software" : "hardware or software";
  }
  #fullConfig(c, base) {
    c.info.codec = base.codec;
    c.info.description = !!base.description;
    return { ...base, codedWidth: c.width, codedHeight: c.height, optimizeForLatency: true, hardwareAcceleration: c.ladder[c.rung].hw };
  }
  #config(c) {
    const base = c.adapter.config();
    return base ? this.#fullConfig(c, base) : null;
  }
  /**
   * A context the app destroyed: what it submitted still completes, as on a
   * hardware decoder (ffmpeg destroys its context at a size change while
   * pictures it decoded ahead are still to be read): the decoder is flushed,
   * then closed; pictures it gave nothing for fail.
   */
  #retireCtx(c) {
    this.#unpark(c);
    if (c.timer) clearTimeout(c.timer);
    c.timer = null;
    c.history = null;
    this.#closeInfo(c);
    const dec = c.decoder;
    if (!dec || dec.state !== "configured" || c.stale || !c.pending.size) return this.#freeCtx(c, "its context was destroyed");
    const done = (why2) => {
      const left = [...c.pending.values()];
      c.pending.clear();
      this.#closeDecoder(c);
      this.#endHeld(c);
      for (const id of left) {
        const p = this.#pic(id);
        if (p) this.#finish(p, "error", why2);
      }
    };
    c.flushing = dec;
    dec.flush().then(
      () => done("its context was destroyed before the decoder gave it"),
      () => done("its context was destroyed")
    );
  }
  /** The context's stats move to the closed ones (the last few are kept). */
  #closeInfo(c) {
    if (!this.#shared.open.delete(c.info)) return;
    c.info.open = false;
    c.info.adapter = c.adapter.info?.() ?? {};
    this.#shared.closed.push(c.info);
    if (this.#shared.closed.length > CLOSED_KEPT2) this.#shared.closed.shift();
  }
  #freeCtx(c, reason) {
    this.#closeDecoder(c);
    this.#endHeld(c);
    this.#closeInfo(c);
    if (c.timer) clearTimeout(c.timer);
    c.timer = null;
    for (const p of [...this.#pics.values(), ...this.#orphans.values()]) if (p.ctx === c.id && p.state === "pending") this.#finish(p, "error", reason);
    c.pending.clear();
    c.history = null;
  }
  #closeDecoder(c) {
    const dec = c.decoder;
    if (!dec) return;
    c.decoder = null;
    this.#stats.decoders--;
    if (dec.state !== "closed") {
      try {
        dec.close();
      } catch {
      }
    }
  }
  /** A picture is done: the driver is told (its vaSyncSurface returns), and "get"s waiting for it go on. */
  #finish(p, state, error = null) {
    if (p.state !== "pending") return;
    if (this.#orphans.get(p.pic) === p) this.#orphans.delete(p.pic);
    p.state = state;
    p.error = error;
    const c = this.#ctxs.get(p.ctx);
    if (state === "error" && !this.#closed) {
      this.#stats.failed++;
      if (c) c.info.failed++;
    }
    if (c?.timer) this.#progress(c);
    this.#upload(p);
    this.#out(state === "ready" ? { ev: "ready", surface: p.surface, pic: p.pic } : { ev: "error", surface: p.surface, pic: p.pic, err: error });
    const g = p.getters;
    p.getters = [];
    for (const f of g) f();
    for (const a of p.also) {
      if (this.#pics.get(a.pic) !== a) continue;
      a.data = p.data;
      a.width = p.width;
      a.height = p.height;
      if (p.spent) a.spent = true;
      if (p.held && !a.held) {
        a.held = p.held;
        p.held.pics.push(a);
      }
      this.#finish(a, state, error);
    }
    if (p.held) this.#settle(p.held);
  }
  /** A pending picture by id, an orphan too. */
  #pic(id) {
    return this.#pics.get(id) ?? this.#orphans.get(id);
  }
  /** A picture the driver no longer has (its surface freed or rendered again). */
  #forget(id) {
    const p = this.#pics.get(id);
    if (!p) return;
    this.#pics.delete(id);
    if (p.held) {
      const h = p.held;
      p.held = null;
      this.#settle(h);
    }
    if (p.state === "pending" && (p.also.some((a) => this.#pics.get(a.pic) === a) || (p.feeds ?? 0) > 0)) {
      this.#orphans.set(id, p);
      return;
    }
    p.state = "error";
    p.error = "freed";
    p.data = null;
    const g = p.getters;
    p.getters = [];
    for (const f of g) f();
  }
  /** A picture the driver sent, on its surface (the surface's picture before it forgotten). */
  #newPicture(id, sid, ctx) {
    if (!(id > 0) || !Number.isSafeInteger(id)) throw new Error(`a bad picture id ${id}`);
    const old = this.#surfaces.get(sid);
    if (old !== void 0) this.#forget(old);
    this.#forget(id);
    const p = { pic: id, surface: sid, ctx, state: "pending", data: null, width: 0, height: 0, error: null, waited: false, getters: [], also: [], held: null };
    this.#pics.set(id, p);
    this.#surfaces.set(sid, id);
    return p;
  }
  #decode(m, bin) {
    this.#stats.pictures++;
    const p = this.#newPicture(Number(m.pic), Number(m.surface), m.ctx);
    if (Array.isArray(m.display) && m.display.length === 2 && Number(m.display[0]) !== p.surface) p.also.push(this.#newPicture(Number(m.display[1]), Number(m.display[0]), m.ctx));
    const c = this.#ctxs.get(m.ctx);
    if (!c) return this.#finish(p, "error", `no context ${m.ctx}`);
    c.info.pictures++;
    p.width = c.width;
    p.height = c.height;
    const bufs = [];
    let off = 0;
    for (const b of Array.isArray(m.bufs) ? m.bufs : []) {
      const [type, size, num] = (Array.isArray(b) ? b : []).map(Number);
      const len = size * num;
      if (!Number.isSafeInteger(size) || !Number.isSafeInteger(num) || size < 0 || num < 0 || !Number.isSafeInteger(len) || off + len > bin.length) throw new Error(`buffers beyond the frame's ${bin.length} bytes`);
      bufs.push({ type, size, num, data: bin.subarray(off, off + len) });
      off += len;
    }
    const vp = { pic: p.pic, surface: p.surface, profile: c.kind.profile, width: c.width, height: c.height, bufs, refs: Array.isArray(m.refs) ? m.refs.map(Number) : [] };
    this.#unpark(c, vp);
    let chunks;
    try {
      chunks = c.adapter.picture(vp);
    } catch (e) {
      return this.#finish(p, "error", `${c.kind.label}: ${why(e)}`);
    }
    c.info.adapter = c.adapter.info?.() ?? {};
    const outputs = chunks.filter((k) => k.output).length;
    if (!chunks.some((k) => k.output && !k.added)) this.#stats.hidden++;
    const due = this.#due();
    if (due.includes("fail")) this.#finish(p, "error", "a failure the host was asked for (test)");
    for (const k of chunks) {
      if (k.hold && k === chunks[chunks.length - 1]) {
        c.parked = { k, out: k.output ? p : null, p };
        break;
      }
      if (!this.#submit(c, k, k.output ? p : null, p)) return;
    }
    if (!outputs && p.state === "pending") {
      p.data = flatNv12(c.width, c.height, 16);
      this.#finish(p, "ready");
    }
    if (c.timer) this.#progress(c);
    for (const what of due) if (what !== "fail") this.#inject(c, what);
  }
  /** Whether the picture is the parked chunk's, or another surface it writes. */
  #isParked(c, p) {
    return !!c.parked && (c.parked.p === p || c.parked.p.also.includes(p));
  }
  /** The parked chunk, made for the next picture (or none: the guest waits, the context ends), to the decoder. */
  #unpark(c, next = null) {
    const pk = c.parked;
    if (!pk) return;
    c.parked = null;
    let k;
    try {
      k = pk.k.hold(next);
    } catch (e) {
      return this.#finish(pk.p, "error", `${c.kind.label}: ${why(e)}`);
    }
    this.#submit(c, k, pk.out, pk.p);
  }
  /** The injections due at this picture. */
  #due() {
    const out = [];
    for (const j of this.#injections) if (j.left > 0 && ++j.n % j.every === 0) j.left--, out.push(j.what);
    if (out.length) this.#injections = this.#injections.filter((j) => j.left > 0);
    return out;
  }
  /** One chunk to the decoder (made again first if it must be); false when the picture failed. */
  #submit(c, k, out, p, again = false) {
    try {
      if (k.reconfigure || !c.config) {
        const cfg = this.#config(c);
        if (!cfg) {
          this.#finish(p, "error", `${c.kind.label}: no decoder configuration yet`);
          return false;
        }
        if (k.reconfigure && c.decoder && !c.stale) {
          const dec = c.decoder;
          c.flushing = dec;
          dec.flush().then(
            () => c.flushing === dec && (c.flushing = null),
            () => c.flushing === dec && (c.flushing = null)
          );
          dec.configure(cfg);
          c.adapter.reset?.();
          c.tsSeq.clear();
        }
        c.config = cfg;
      }
      const usable = c.decoder && c.decoder.state === "configured" && !c.stale;
      if (k.key) {
        if (!usable) {
          const cfg = c.config;
          if (c.decoder || c.pending.size) this.#restart(c, false);
          if (!c.decoder) this.#makeDecoder(c, cfg);
          else if (cfg !== c.config) c.decoder.configure(cfg);
          c.config = cfg;
        }
        if (usable && !k.reconfigure && c.history && this.#owed(c, c.history.length)) c.keyAt = c.history.length;
        else {
          c.history = [];
          c.historyBytes = 0;
          c.keyAt = 0;
          c.historyConfig = c.config;
        }
      } else if (!usable) {
        if (!c.history) {
          this.#finish(p, "error", c.decoder || c.stale ? "the decoder was lost and no key frame came since" : "the decoder waits for a key frame");
          return false;
        }
        this.#restart(c, true);
        if (!c.decoder) {
          this.#finish(p, "error", "the decoder could not be made again");
          return false;
        }
      } else if (k.restart && c.history) {
        this.#stats.restarts++;
        c.info.restarts++;
        this.#restart(c, true);
        if (!c.decoder) {
          this.#finish(p, "error", "the decoder could not be made again");
          return false;
        }
      }
      const seq = ++c.seq, ts = k.order ?? seq * 64;
      c.fillerTs = 0;
      if (k.key && !c.keyAt) {
        c.histBase = seq;
        c.failPos = -1;
        c.retry = null;
      }
      if (c.history) {
        c.historyBytes += k.data.length;
        if (c.historyBytes > HISTORY_MAX) {
          c.history = null;
          this.#log(`[host] va: more than ${HISTORY_MAX >> 20} MiB since the last key frame: a decoder lost now needs the next key frame`);
        } else c.history.push({ data: k.remake ? k.data : k.data.slice(), ...k.remake ? { remake: k.remake } : {}, key: k.key, pic: out?.pic ?? null, ...k.order !== void 0 ? { order: k.order } : {} });
      }
      if (out && out.state === "pending") c.pending.set(ts, out.pic);
      c.tsSeq.set(ts, seq);
      if (k.added) this.#stats.showExisting++;
      c.lastInput = now2();
      c.sinceInput = true;
      c.decoder.decode(new this.#wc.EncodedVideoChunk({ type: k.key ? "key" : "delta", timestamp: ts, data: k.data }));
      this.#opts.dump?.({ ctx: c.id, profile: c.kind.profile, key: k.key, data: k.data });
      return true;
    } catch (e) {
      c.stale = true;
      this.#stats.errors++;
      if (!again && !c.everOutput && this.#fallback(c, e)) return this.#submit(c, k, out, p, true);
      this.#finish(p, "error", `VideoDecoder: ${why(e)}`);
      return false;
    }
  }
  /** Whether a chunk among the history's first `n` is a picture still to come out. */
  #owed(c, n) {
    const owed = new Set(c.pending.values());
    for (let i = 0; i < n; i++) if (c.history[i].pic !== null && owed.has(c.history[i].pic) && this.#pic(c.history[i].pic)?.state === "pending") return true;
    return false;
  }
  /** The history from its newest key chunk on, once nothing before it is owed. */
  #trim(c) {
    if (!c.keyAt || !c.history || this.#owed(c, c.keyAt)) return;
    const gone = c.history.splice(0, c.keyAt);
    for (const k of gone) c.historyBytes -= k.data.length;
    c.histBase += c.keyAt;
    c.failPos = -1;
    c.retry = null;
    c.keyAt = 0;
  }
  #makeDecoder(c, config) {
    const dec = new this.#wc.VideoDecoder({
      output: (f) => this.#output(c, dec, f),
      error: (e) => this.#failed(c, dec, e)
    });
    c.decoder = dec;
    c.tsSeq.clear();
    this.#stats.decoders++;
    dec.configure(config);
    c.adapter.reset?.();
    c.stale = false;
    c.lastOut = c.seq;
    return dec;
  }
  /**
   * A new decoder, and the history decoded into it again: all of it
   * (`full`, a delta chunk follows) or up to the last chunk of a picture
   * still pending. Outputs of pictures no longer pending are dropped;
   * pending pictures the history cannot give fail.
   */
  #restart(c, full) {
    const waiting = /* @__PURE__ */ new Set();
    for (const id of c.pending.values()) if (this.#pic(id)?.state === "pending") waiting.add(id);
    c.pending.clear();
    this.#closeDecoder(c);
    c.stale = false;
    const h = c.history;
    let end = -1;
    if (h) {
      if (full) end = h.length - 1;
      else for (let i = 0; i < h.length; i++) if (h[i].pic !== null && waiting.has(h[i].pic)) end = i;
    }
    try {
      if (h && c.historyConfig && (full || end >= 0)) {
        const cfg = this.#config(c) ?? c.historyConfig;
        const dec = this.#makeDecoder(c, cfg);
        c.config = c.historyConfig = cfg;
        c.histBase = c.seq + 1;
        c.retry = c.retryNext ? dec : null;
        c.retryNext = false;
        for (let i = 0; i <= end; i++) {
          const k = h[i], seq = ++c.seq, ts = k.order ?? seq * 64;
          if (k.pic !== null && waiting.delete(k.pic)) c.pending.set(ts, k.pic);
          c.tsSeq.set(ts, seq);
          dec.decode(new this.#wc.EncodedVideoChunk({ type: k.key ? "key" : "delta", timestamp: ts, data: k.remake ? k.remake() : k.data }));
        }
        c.fillerTs = 0;
        c.lastInput = now2();
        c.sinceInput = true;
        this.#stats.replays++;
        this.#stats.replayed += end + 1;
        c.info.replays++;
      }
    } catch (e) {
      this.#log(`[host] va: the replay failed: ${why(e)}`);
      this.#closeDecoder(c);
      c.history = null;
      for (const id of c.pending.values()) waiting.add(id);
      c.pending.clear();
    }
    for (const id of waiting) {
      const p = this.#pic(id);
      if (p) this.#finish(p, "error", "the decoder was lost before its picture came, and no key frame to replay from");
    }
  }
  #output(c, dec, frame) {
    this.#stats.frames++;
    if (dec !== c.decoder || this.#closed) return frame.close();
    const ts = frame.timestamp, id = c.pending.get(ts), seq = c.tsSeq.get(ts);
    c.pending.delete(ts);
    c.tsSeq.delete(ts);
    c.everOutput = true;
    c.info.frames++;
    c.info.format = frame.format;
    if (c.sinceInput) {
      c.sinceInput = false;
      const l = now2() - c.lastInput;
      c.latency = c.latency ? 0.8 * c.latency + 0.2 * l : l;
      c.info.latencyMs = Math.round(c.latency * 10) / 10;
    }
    this.#trim(c);
    if (seq !== void 0 && seq > c.lastOut) c.lastOut = seq;
    const p = id === void 0 ? void 0 : this.#pic(id);
    if (id !== void 0 && id === c.lastFiller) {
      c.fillerMisses = 0;
      c.fillerDepth = Math.max(1, c.fillerGiven);
      c.fillerStreak++;
      c.lastFiller = 0;
    }
    const early = id !== void 0 && c.flushing !== dec && c.adapter.mode() === "model" && !!c.adapter.held?.(id);
    this.#progress(c);
    if (!p || p.state !== "pending") frame.close();
    else {
      const cs = frame.colorSpace;
      c.info.colorSpace = cs ? `${cs.matrix ?? "null"} ${cs.fullRange === true ? "full" : cs.fullRange === false ? "limited" : "null"}` : null;
      c.colour = cs ? { primaries: cs.primaries ?? null, transfer: cs.transfer ?? null, matrix: cs.matrix ?? null, fullRange: cs.fullRange ?? null } : null;
      const h = { frame, ctx: c, pics: [p], copy: null };
      p.held = h;
      if (++this.#stats.framesHeld > this.#stats.framesHeldPeak) this.#stats.framesHeldPeak = this.#stats.framesHeld;
      if (this.#holds(p)) {
        this.#held.push(h);
        this.#finish(p, "ready");
        this.#settle(h);
        this.#cap(c);
      } else
        void this.#copy(h).then((ok) => {
          if (this.#pic(p.pic) !== p || p.state !== "pending") return;
          if (ok) this.#finish(p, "ready");
          else this.#finish(p, "error", `VideoFrame.copyTo: ${h.err}`);
        });
    }
    if (early) {
      c.info.early++;
      this.#conservative(c, "the decoder gave a picture the model said it still held");
    }
  }
  /**
   * The decoder is not the one the adapter's model describes: the context
   * goes conservative, for good, and later contexts of the profile start
   * so. True when the decoder was made again (the adapter's chunks changed).
   */
  #conservative(c, reason, replay = true) {
    if (c.adapter.mode() === "conservative") return false;
    let restart = false;
    try {
      restart = c.adapter.conservative?.(reason) ?? false;
    } catch (e) {
      this.#log(`[host] va: ${c.kind.label}: conservative mode: ${why(e)}`);
    }
    c.info.mode = c.adapter.mode();
    c.info.modeWhy = reason;
    c.info.adapter = c.adapter.info?.() ?? {};
    this.#stats.modeSwitches++;
    this.#shared.learned.add(c.kind.profile);
    this.#log(`[host] va: ${c.kind.label} ${c.width}x${c.height} (context ${c.id}, ${c.info.codec ?? c.kind.probe}, ${c.info.decoder}${c.info.format ? `, ${c.info.format} frames` : ""}): conservative mode: ${reason}`);
    if (!restart || !replay || !c.history || !c.decoder || c.stale) return false;
    this.#stats.restarts++;
    c.info.restarts++;
    this.#restart(c, true);
    return true;
  }
  /** The next configuration of the ladder, for a context whose decoder failed before any output; false when none is left. */
  #fallback(c, err) {
    if (c.rung + 1 >= c.ladder.length) {
      if (!this.#shared.broken.has(c.kind.profile)) {
        this.#shared.broken.add(c.kind.profile);
        this.#log(`[host] va: ${c.kind.label}: every configuration failed before a picture (${why(err)}), though isConfigSupported said yes: not offered to later connections`);
      }
      return false;
    }
    const from = c.ladder[c.rung];
    const to = c.ladder[++c.rung];
    c.adapter.variant?.(to.variant);
    c.config = null;
    c.historyConfig = this.#config(c) ?? c.historyConfig;
    c.retryNext = false;
    c.failPos = -1;
    c.retry = null;
    c.info.fallbacks++;
    this.#stats.fallbacks++;
    c.info.hardwareAcceleration = to.hw;
    c.info.mode = c.adapter.mode();
    if (c.info.mode === "conservative") c.info.modeWhy ??= "the packaging the decoder takes has no model";
    c.info.decoder = this.#kindOf(c.kind.profile, to.hw);
    c.info.adapter = c.adapter.info?.() ?? {};
    this.#log(`[host] va: ${c.kind.label} ${c.width}x${c.height}: the decoder failed before its first picture (${why(err)}) with ${from.hw}${c.adapter.variants ? `, variant ${from.variant}` : ""}: trying ${to.hw}${c.adapter.variants ? `, ${JSON.stringify(c.info.adapter.packaging ?? to.variant)}` : ""}`);
    return true;
  }
  #failed(c, dec, err) {
    if (c.decoder !== dec) return;
    const reclaimed = err?.name === "QuotaExceededError";
    const what = `${c.kind.label} ${c.width}x${c.height}`;
    c.decoder = null;
    this.#stats.decoders--;
    c.stale = true;
    if (!reclaimed && !c.everOutput && (err?.name === "NotSupportedError" || c.seq - c.histBase < 3) && this.#fallback(c, err)) {
      this.#stats.errors++;
      if (c.pending.size && c.history) this.#restart(c, true);
      return;
    }
    if (reclaimed) {
      this.#stats.reclaims++;
      c.retryNext = false;
      if (this.#opts.log ?? true) this.#log(`[va] the browser reclaimed the decoder (${what}): ${why(err)}; made again with the stream since its last key frame`);
    } else {
      this.#stats.errors++;
      if (this.#opts.log ?? true) this.#log(`[va] decoder error (${what}): ${err?.name ?? "Error"}: ${why(err)}`);
      const done = c.history ? c.lastOut - c.histBase + 1 : 0, again = dec === c.retry && done <= c.failPos;
      c.failPos = done;
      c.retryNext = true;
      if (again) {
        c.history = null;
        if (this.#opts.log ?? true) this.#log(`[va] the replay failed at the same place: pictures fail until the next key frame`);
      }
    }
    if (!c.pending.size) return;
    if (!c.history) {
      const pending = [...c.pending.values()];
      c.pending.clear();
      c.history = null;
      for (const id of pending) {
        const p = this.#pic(id);
        if (p) this.#finish(p, "error", `the decoder failed: ${why(err)}`);
      }
      return;
    }
    this.#restart(c, true);
  }
  /** Whether the driver waits for a picture of the context: 2 for one the adapter says the decoder holds, 1 for another, 0 for none. */
  #waited(c) {
    let w = 0;
    for (const p of this.#waitable(c)) {
      if (c.adapter.held?.(p.pic)) return 2;
      w = 1;
    }
    return w;
  }
  /** The first decoded of the pictures the driver waits for (not one the model says is held), or undefined. */
  #waitedPic(c) {
    let best;
    for (const p of this.#waitable(c)) if (best === void 0 || p.pic < best) best = p.pic;
    return best;
  }
  /** The context's pending pictures the driver waits for: its surfaces' and orphans (a video processing output waits for one). */
  *#waitable(c) {
    for (const m of [this.#pics, this.#orphans]) for (const p of m.values()) if (p.ctx === c.id && p.state === "pending" && p.waited) yield p;
  }
  /** How long the hold timer runs: short for a picture the model knows is held; else a multiple of the decode latency (the most until there is a sample). */
  #holdMs(c, w) {
    if (w === 2) return HELD_MS;
    const [lo, hi, first] = c.adapter.mode() === "model" ? MODEL_HOLD : CONSERVATIVE_HOLD;
    if (!c.latency) return first;
    return Math.min(hi, Math.max(lo, c.adapter.mode() === "model" ? 8 * c.latency + 10 : 3 * c.latency + 5));
  }
  /** The hold timer: runs while the driver waits for a picture of the context, restarted by every output and input. */
  #arm(c) {
    const w = this.#waited(c);
    if (!c.timer && w) c.timer = setTimeout(() => this.#hold(c), this.#holdMs(c, w));
  }
  #progress(c) {
    if (c.timer) clearTimeout(c.timer);
    c.timer = null;
    this.#arm(c);
  }
  /**
   * The hold timer fired: no output while the driver waits for a picture.
   * A decoder still working (decodeQueueSize) is left alone. In model mode a
   * picture the model says is out by now means the decoder is not the
   * modelled one: the context goes conservative. In conservative mode the
   * adapter's filler (a chunk that changes no state) makes the decoder give
   * what it holds; failing that (none, or it did not release the picture)
   * the decoder is flushed, and the next delta chunk makes it again with
   * the history replayed (a flushed decoder needs a key chunk). Pictures a
   * flush does not give were dropped: the adapter may declare more and the
   * replay gives them. Without a usable decoder (it failed or was
   * reclaimed) it is made again now.
   */
  #hold(c, forced = false) {
    c.timer = null;
    if (this.#closed || this.#ctxs.get(c.id) !== c || !forced && !this.#waited(c)) return;
    this.#unpark(c);
    const dec = c.decoder;
    if (!dec || dec.state !== "configured" || c.stale) {
      if (c.pending.size) this.#restart(c, true);
      this.#arm(c);
      return;
    }
    if (!forced && (dec.decodeQueueSize ?? 0) > 0) return this.#arm(c);
    const w = forced ? 0 : this.#waited(c);
    if (!forced) {
      this.#stats.holdFires++;
      c.info.holdFires++;
    }
    if (w === 1 && c.adapter.mode() === "model" && this.#conservative(c, `a picture the model said was out did not come in ${Math.round(this.#holdMs(c, 1))} ms`)) return this.#arm(c);
    if (w === 1 && c.adapter.mode() === "conservative" && this.#push(c, true)) return;
    this.#stats.flushes++;
    c.info.flushes++;
    if (forced || w !== 2) this.#log(forced ? "[host] va: the decoder flushed (test)" : `[host] va: the decoder held a picture for ${Math.round(this.#holdMs(c, w))} ms with nothing queued: flushed`);
    c.stale = true;
    c.sinceInput = false;
    c.flushing = dec;
    dec.flush().then(
      () => {
        if (c.flushing === dec) c.flushing = null;
        if (c.decoder !== dec) return;
        const left = [];
        for (const id of c.pending.values()) if (this.#pic(id)?.state === "pending") left.push(id);
        if (!left.length) return c.pending.clear();
        this.#stats.dropped += left.length;
        c.info.dropped += left.length;
        this.#conservative(c, `the decoder dropped ${left.length} picture(s)`, false);
        let deeper = false;
        try {
          deeper = !!c.history && !!c.adapter.dropped?.(left);
        } catch (e) {
          this.#log(`[host] va: ${c.kind.label}: ${why(e)}`);
        }
        if (deeper) {
          this.#stats.restarts++;
          c.info.restarts++;
          c.info.adapter = c.adapter.info?.() ?? {};
          this.#restart(c, true);
          return this.#arm(c);
        }
        c.pending.clear();
        for (const id of left) {
          const p = this.#pic(id);
          if (p) this.#finish(p, "error", "the decoder gave no picture for it");
        }
      },
      () => {
        if (c.flushing === dec) c.flushing = null;
      }
    );
  }
  /**
   * Fillers for the picture the guest waits for: as many at once as it
   * took last time, then one more each time the timer fires again, as far
   * as the adapter can make them. False when none went in (none can be made,
   * or after 3 pictures in a row that fillers did not release): a flush.
   */
  #push(c, stalled) {
    const dec = c.decoder;
    if (!dec || c.fillerMisses >= 3) return false;
    const pic = this.#waitedPic(c);
    if (pic === void 0) return false;
    if (pic !== c.lastFiller) c.lastFiller = pic, c.fillerGiven = 0;
    let n = 0;
    try {
      for (const want = c.fillerGiven ? 1 : c.fillerDepth; n < want && c.fillerGiven < FILLERS_MAX && c.fillerTs < 63; n++) {
        const f = c.adapter.filler?.(pic, c.fillerGiven);
        if (!f) break;
        c.fillerTs++;
        c.fillerGiven++;
        dec.decode(new this.#wc.EncodedVideoChunk({ type: "delta", timestamp: f.order ?? c.seq * 64 + c.fillerTs, data: f.data }));
        this.#stats.fillers++;
        c.info.fillers++;
      }
    } catch (e) {
      this.#log(`[host] va: a filler failed: ${why(e)}`);
    }
    if (n) {
      c.lastInput = now2();
      c.sinceInput = true;
      this.#progress(c);
      return true;
    }
    if (stalled) {
      if (c.fillerGiven) c.fillerMisses++;
      c.fillerStreak = 0;
      c.lastFiller = 0;
    }
    return false;
  }
  // ---- frame lifetime (va.md, Frame lifetime) ----
  /** Whether a picture's frame is held for a later consumer rather than copied to NV12 now: only where a GPU draw could take it, and nothing wants its NV12 already. */
  #holds(p) {
    if (!this.#shared.gpu?.video || this.#opts.upload === "cpu" || p.getters.length > (p.feeds ?? 0)) return false;
    for (const x of [p, ...p.also]) if (this.#bound.get(x.surface)?.rgb === false) return false;
    return true;
  }
  /** A held frame none of whose pictures the driver still has (and that no copy took): closed. */
  #settle(h) {
    if (h.frame && !h.copy && !h.pics.some((x) => x.held === h && this.#pics.get(x.pic) === x)) this.#drop(h);
  }
  /** A held frame closed uncopied; `spent`: the GPU took it (its pictures have no exact pixels left). */
  #drop(h, spent = false) {
    const i = this.#held.indexOf(h);
    if (i >= 0) this.#held.splice(i, 1);
    if (!h.frame) return;
    try {
      h.frame.close();
    } catch {
    }
    h.frame = null;
    this.#stats.framesHeld--;
    for (const x of h.pics)
      if (x.held === h) {
        x.held = null;
        if (spent) x.spent = true;
      }
  }
  /** A held frame copied to NV12 (into each of its pictures) and closed; true once copied. */
  #copy(h) {
    if (h.copy) return h.copy;
    const i = this.#held.indexOf(h);
    if (i >= 0) this.#held.splice(i, 1);
    const f = h.frame;
    if (!f) return h.copy = Promise.resolve(false);
    h.frame = null;
    const t = now2();
    h.copy = frameToNv12(f, this.#log).then(
      (r) => {
        this.#stats.framesHeld--;
        this.#stats.copies++;
        this.#stats.copyMs += now2() - t;
        h.ctx.lastGood = r;
        for (const x of h.pics)
          if (x.held === h) {
            x.held = null;
            x.data = r.data;
            x.width = r.width;
            x.height = r.height;
          }
        return true;
      },
      (e) => {
        this.#stats.framesHeld--;
        h.err = why(e);
        for (const x of h.pics) if (x.held === h) x.held = null;
        return false;
      }
    );
    return h.copy;
  }
  /** More than HOLD_MAX frames held for the context: the oldest copied to NV12 and closed (as every frame was before the GPU path). */
  #cap(c) {
    let n = 0;
    for (const h of this.#held) if (h.ctx === c) n++;
    for (const h of [...this.#held]) {
      if (n <= HOLD_MAX) break;
      if (h.ctx !== c) continue;
      n--;
      this.#stats.framesEvicted++;
      void this.#copy(h);
    }
  }
  /** The context ends: its held frames are copied to NV12 (its pictures may still be read), or closed when the stream ends. */
  #endHeld(c) {
    for (const h of [...this.#held]) if (h.ctx === c) this.#closed ? this.#drop(h) : void this.#copy(h);
  }
  /** A video processing output goes the CPU way, and why (counted per reason: the text before " ("; the first of each logged). */
  #cpuWay(reason) {
    const key = reason.split(" (")[0];
    this.#stats.gpuFallbacks[key] = (this.#stats.gpuFallbacks[key] ?? 0) + 1;
    if (!this.#cpuWhy.has(key)) {
      this.#cpuWhy.add(key);
      this.#log(`[host] va: video processing on the CPU (copy to NV12, convert, upload) rather than the GPU: ${reason}`);
    }
  }
  /**
   * Video processing on the GPU: the input's held VideoFrame drawn into the
   * BGRX surface's texture (the browser converts by the frame's colour
   * space, which must be the conversion asked for), its visible picture top
   * left, cropped to the surface; the rest black. Null when done (the
   * frame then closed uncopied), else why not (nothing written).
   */
  #draw(q, src) {
    const gpu = this.#shared.gpu, b = this.#bound.get(q.surface), conv = q.conv;
    if (!b?.rgb) return "not exported (yet)";
    if (!gpu?.video) return "no GPU upload (no renderer)";
    if (this.#opts.upload === "cpu") return "upload: cpu";
    const h = src.held;
    if (!h?.frame) return src.data ? "copied to NV12 already (read back first, or over the cap)" : "no frame";
    const f = h.frame;
    const r = f.visibleRect ?? { x: 0, y: 0, width: f.displayWidth, height: f.displayHeight };
    if (f.displayWidth !== r.width || f.displayHeight !== r.height) return `display size (${f.displayWidth}x${f.displayHeight} for a ${r.width}x${r.height} picture: drawn scaled)`;
    const fc = frameConversion(f);
    if (!fc || fc.bt601 !== conv.bt601 || fc.full !== conv.inFull) return `colour (the frame's ${fc ? convName(fc) : `matrix ${f.colorSpace?.matrix}`}, asked ${convName({ bt601: conv.bt601, full: conv.inFull })})`;
    if (!conv.outFull) return "limited-range RGB asked";
    const w = Math.min(r.width, b.width), hh = Math.min(r.height, b.height);
    const t = now2();
    if (b.extent[0] > w || b.extent[1] > hh) {
      const black = gpu.write(b.y, { x: 0, y: 0, width: b.width, height: b.height }, (dst) => {
        dst.fill(0);
        for (let i = 3; i < dst.length; i += 4) dst[i] = 255;
      });
      if (!black) return "the black fill failed";
      b.extent = [0, 0];
    }
    let err;
    try {
      err = gpu.video(b.y, f, w, hh);
    } catch (e) {
      err = why(e);
    }
    if (err) return `the draw failed (${err})`;
    this.#stats.gpuUploads++;
    this.#stats.gpuUploadMs += now2() - t;
    b.extent = [w, hh];
    b.pic = q.pic;
    q.width = r.width;
    q.height = r.height;
    if (this.#keepNv12 || this.#opts.verify)
      void this.#copy(h).then(() => {
        if (this.#opts.verify && b.pic === q.pic && src.data) b.ref = { data: src.data, width: src.width, height: src.height, conv };
      });
    else this.#drop(h, true);
    return null;
  }
  /**
   * A video processing output read back (BGRX, pitch width * 4): its
   * exported texture where its picture was written there (what importers
   * see, GPU-drawn or not), else its input's NV12 converted on the CPU.
   */
  #getBgrx(m, q) {
    const b = this.#bound.get(q.surface), gpu = this.#shared.gpu;
    let data = null, w = 0, h = 0;
    const failed = q.state === "error" ? q.error ?? "failed" : void 0;
    if (b?.rgb && b.pic === q.pic && gpu?.read) {
      data = gpu.read(b.y, { x: 0, y: 0, width: b.width, height: b.height });
      w = b.width, h = b.height;
    }
    if (!data) {
      let nv = q.data, nw = q.width, nh = q.height;
      if (q.state === "error" || !nv) {
        const g = this.#ctxs.get(this.#pic(q.from ?? 0)?.ctx ?? -1)?.lastGood;
        if (g) nv = g.data, nw = g.width, nh = g.height;
        else nw ||= 16, nh ||= 16, nv = flatNv12(nw, nh, 128);
      }
      const l = nv12Layout(nw, nh);
      w = nw, h = nh, data = new Uint8Array(w * h * 4);
      nv12ToBgrx(nv, nw, nh, l.pitch, l.offsets[1], data, w, h, q.conv);
    }
    this.#stats.readbacks++;
    this.#stats.bytesRead += data.length;
    this.#reply(m.r, { pic: q.pic, format: "BGRX", width: w, height: h, pitches: [w * 4], offsets: [0], ...failed ? { failed } : {} }, data);
  }
  async #get(m) {
    const p = this.#pics.get(m.pic);
    if (!p || p.surface !== m.surface) return this.#reply(m.r, { err: `no picture ${m.pic} of surface ${m.surface}` });
    const pc = this.#ctxs.get(p.ctx);
    if (p.state === "pending" && pc && this.#isParked(pc, p)) this.#unpark(pc);
    if (p.state === "pending") await new Promise((res) => p.getters.push(res));
    if (this.#pics.get(m.pic) !== p) return this.#reply(m.r, { err: `picture ${m.pic} was freed` });
    if (p.conv) return this.#getBgrx(m, p);
    if (p.held) {
      await this.#copy(p.held);
      if (this.#pics.get(m.pic) !== p) return this.#reply(m.r, { err: `picture ${m.pic} was freed` });
    }
    let data = p.data, w = p.width, h = p.height;
    let failed;
    if (p.state !== "error" && !data && p.spent) {
      p.state = "error";
      p.error = "its frame went to the GPU (video processing) uncopied; frames are copied to NV12 too from now on";
      if (!this.#keepNv12) this.#log(`[host] va: a picture was read back after video processing drew its frame on the GPU: a stand-in for it; this stream's frames are copied to NV12 as well from now on`);
      this.#keepNv12 = true;
    }
    if (p.state === "error") {
      failed = p.error ?? "failed";
      const g = this.#ctxs.get(p.ctx)?.lastGood;
      if (g) data = g.data, w = g.width, h = g.height;
      else data = flatNv12(w || 16, h || 16, 128), w ||= 16, h ||= 16;
    }
    if (!data) return this.#reply(m.r, { err: `picture ${m.pic} was read back already` });
    if (!this.#bound.has(p.surface)) p.data = null;
    const l = nv12Layout(w, h);
    this.#stats.readbacks++;
    this.#stats.bytesRead += data.length;
    this.#reply(m.r, { pic: p.pic, format: "NV12", width: w, height: h, pitches: [l.pitch, l.pitch], offsets: l.offsets, ...failed ? { failed } : {} }, data);
  }
  /**
   * vaExportSurfaceHandle (va/PROTOCOL.md "export"): the surface's planes
   * are in guest resources the driver made (`res`: Y as R8, CbCr as R8G8),
   * which the host fills from here on with each of the surface's pictures
   * as it completes, before its notice, so a guest that syncs the surface
   * (or got this reply for a picture that was done) samples it complete.
   * A picture done before the export is uploaded now, before the reply.
   */
  async #export(m) {
    const gpu = this.#shared.gpu;
    if (!gpu) return { err: "no zero-copy output on this host (no virtio-gpu device with 3D)" };
    const sid = Number(m.surface), w = Number(m.width), h = Number(m.height), rgb = m.format === "BGRX";
    const res = Array.isArray(m.res) ? m.res.map(Number) : [];
    if (!(w > 0 && h > 0 && w <= 16384 && h <= 16384) || res.length !== (rgb ? 1 : 2) || !res.every((r) => r > 0 && Number.isSafeInteger(r))) return { err: "a bad export" };
    this.#stats.exports++;
    let b = this.#bound.get(sid);
    if (!b || b.y !== res[0] || b.uv !== (res[1] ?? 0) || b.width !== w || b.height !== h || b.rgb !== rgb) {
      if (!b) this.#stats.exported++;
      b = { y: res[0], uv: res[1] ?? 0, width: w, height: h, pic: -1, rgb, extent: [w, h] };
      this.#bound.set(sid, b);
    }
    const id = this.#surfaces.get(sid);
    const p = id === void 0 ? void 0 : this.#pics.get(id);
    if (!p) {
      if (b.pic !== 0 && !this.#writePlanes(b, flatNv12(w, h, 16), w, h)) return { err: "the renderer has no such resource (or no renderer)" };
      b.pic = 0;
      return {};
    }
    if (p.state !== "pending" && b.pic !== p.pic) {
      if (p.held) await this.#copy(p.held);
      if (!this.#upload(p)) return { err: "the renderer has no such resource (or no renderer)" };
    }
    return {};
  }
  /**
   * The guest's pixels of an exported surface (va/PROTOCOL.md "put": what it
   * wrote with vaPutImage or through a derived image) into its resources,
   * before the reply, so a compositor sampling them after the guest's next
   * commit shows them. NV12 in nv12Layout() or BGRX rows of `pitch` bytes,
   * the surface's size and format as exported.
   */
  #put(m, bin) {
    const gpu = this.#shared.gpu;
    const b = this.#bound.get(Number(m.surface));
    if (!gpu || !b) return { err: "the surface is not exported" };
    const w = Number(m.width), h = Number(m.height), rgb = m.format === "BGRX", pitch = Number(m.pitch);
    if (rgb !== b.rgb || w !== b.width || h !== b.height) return { err: `${m.format} ${w}x${h} is not the surface as exported` };
    if (rgb) {
      if (!(Number.isSafeInteger(pitch) && pitch >= w * 4 && bin.length >= pitch * (h - 1) + w * 4)) return { err: "a bad BGRX layout" };
      const t = now2();
      let ok = false;
      try {
        ok = gpu.write(b.y, { x: 0, y: 0, width: w, height: h }, (dst) => {
          if (dst.length !== w * h * 4) throw new Error("another format");
          for (let y = 0; y < h; y++) dst.set(bin.subarray(y * pitch, y * pitch + w * 4), y * w * 4);
        });
      } catch {
      }
      b.extent = [w, h];
      b.ref = void 0;
      if (!this.#counted(b, ok, w * h * 4, t)) return { err: "the renderer has no such resource (or no renderer)" };
    } else {
      if (bin.length < nv12Layout(w, h).size) return { err: "a short NV12 picture" };
      if (!this.#writePlanes(b, bin, w, h)) return { err: "the renderer has no such resource (or no renderer)" };
    }
    b.pic = -2;
    this.#stats.puts++;
    this.#stats.putBytes += bin.length;
    return {};
  }
  /** A done picture into its surface's exported resources, if the surface has some (the stand-in for a failed one, as a readback gets). */
  #upload(p) {
    const b = this.#bound.get(p.surface);
    if (!b || b.pic === p.pic || this.#closed) return true;
    if (this.#surfaces.get(p.surface) !== p.pic) return true;
    let data = p.data, w = p.width, h = p.height;
    if (p.state === "error" || !data) {
      const g = this.#ctxs.get(p.ctx)?.lastGood;
      if (p.state !== "error" && !this.#uploadWarned) {
        this.#uploadWarned = true;
        this.#log("[host] va: a picture read back before its surface was exported has no pixels left for the export: grey instead");
      }
      if (p.state === "error" && g) data = g.data, w = g.width, h = g.height;
      else w ||= b.width, h ||= b.height, data = flatNv12(w, h, 128);
    }
    b.pic = p.pic;
    return this.#writePlanes(b, data, w, h, p.conv);
  }
  /**
   * Video processing (va/PROTOCOL.md "vpp"): a picture on a BGRX surface that
   * is its input picture converted, done when that is (from the host's NV12
   * copy: nothing decoded again, nothing read back); its pixels exist only
   * in the surface's exported resource.
   */
  #vpp(m) {
    const src = this.#pic(Number(m.srcPic));
    const q = this.#newPicture(Number(m.pic), Number(m.surface), 0);
    q.conv = { bt601: m.matrix === "bt601", inFull: !!m.inFull, outFull: m.outFull !== false };
    const asked = `${convName({ bt601: q.conv.bt601, full: q.conv.inFull })} to ${q.conv.outFull ? "full" : "limited"}-range RGB`;
    if (asked !== this.#vppAsked) this.#log(`[host] va: video processing asked for ${this.#vppAsked = asked}`);
    q.from = Number(m.srcPic);
    if (!src || src.surface !== Number(m.src)) return this.#finish(q, "error", `no picture ${m.srcPic} of surface ${m.src} to process`);
    const done = () => {
      if (this.#pics.get(q.pic) !== q || q.state !== "pending") return;
      if (src.state !== "ready") return this.#finish(q, "error", `its input ${src.error ?? "failed"}`);
      const no = this.#draw(q, src);
      if (!no) return this.#finish(q, "ready");
      this.#cpuWay(no);
      const fill = () => {
        if (this.#pics.get(q.pic) !== q || q.state !== "pending") return;
        q.data = src.data;
        q.width = src.width;
        q.height = src.height;
        this.#finish(q, "ready");
      };
      if (src.held) void this.#copy(src.held).then(fill);
      else fill();
    };
    if (src.state === "pending") {
      src.feeds = (src.feeds ?? 0) + 1;
      src.getters.push(() => {
        src.feeds--;
        done();
      });
    } else done();
  }
  /**
   * A decoded picture of the surface as an encode's input (va-enc.ts;
   * va/PROTOCOL.md "enc"): when it is done, its held frame (open only
   * during `use`: the encoder clones it) or its NV12; the stand-in a
   * readback gets where it failed or its pixels are gone. Waited for as a
   * video processing input is (a feed: its surface decoded into again
   * first does not take it away).
   */
  #encSource(id, surface, use) {
    const src = this.#pic(id);
    if (!src || src.surface !== surface || src.conv) return use(null);
    const done = () => {
      if (src.state === "ready" && src.held?.frame) return use({ frame: src.held.frame, data: null, width: src.width, height: src.height });
      if (src.state === "ready" && src.data) return use({ frame: null, data: src.data, width: src.width, height: src.height, colorSpace: this.#ctxs.get(src.ctx)?.colour ?? null });
      const failed = src.state === "error" ? src.error ?? "failed" : "its pixels were taken (read back, or drawn on the GPU)";
      const g = this.#ctxs.get(src.ctx)?.lastGood;
      if (g) return use({ frame: null, data: g.data, width: g.width, height: g.height, failed });
      const w = src.width || 16, h = src.height || 16;
      use({ frame: null, data: flatNv12(w, h, 128), width: w, height: h, failed });
    };
    if (src.state !== "pending") return done();
    src.feeds = (src.feeds ?? 0) + 1;
    src.getters.push(() => {
      src.feeds--;
      done();
    });
  }
  /** A w x h NV12 picture (nv12Layout) into a binding's two textures (or, converted, its BGRX one), top left, the rest black. */
  #writePlanes(b, nv12, w, h, conv) {
    const gpu = this.#shared.gpu;
    const t = now2();
    const { pitch, offsets } = nv12Layout(w, h);
    const sized = (dst, n) => {
      if (dst.length !== n) throw new Error(`resource of ${dst.length} bytes for ${n}: another format`);
    };
    if (b.rgb) {
      let ok2 = false;
      try {
        ok2 = gpu.write(b.y, { x: 0, y: 0, width: b.width, height: b.height }, (dst) => {
          sized(dst, b.width * b.height * 4);
          nv12ToBgrx(nv12, w, h, pitch, offsets[1], dst, b.width, b.height, conv ?? { bt601: h < 720, inFull: false, outFull: true });
        });
      } catch {
      }
      if (ok2) {
        b.extent = [Math.min(w, b.width), Math.min(h, b.height)];
        if (conv) {
          this.#stats.cpuConversions++;
          this.#stats.cpuConversionMs += now2() - t;
        }
      }
      return this.#counted(b, ok2, b.width * b.height * 4, t);
    }
    const plane = (res, pw, ph, bpp, off, rows, rowBytes, fill) => gpu.write(res, { x: 0, y: 0, width: pw, height: ph }, (dst) => {
      sized(dst, pw * ph * bpp);
      const line = pw * bpp, n = Math.min(rowBytes, line);
      for (let y = 0; y < ph; y++) {
        const o = y * line;
        if (y < rows) {
          dst.set(nv12.subarray(off + y * pitch, off + y * pitch + n), o);
          if (n < line) dst.fill(fill, o + n, o + line);
        } else dst.fill(fill, o, o + line);
      }
    });
    const cw = b.width + 1 >> 1, ch = b.height + 1 >> 1;
    let ok = false;
    try {
      ok = plane(b.y, b.width, b.height, 1, 0, h, w, 16) && plane(b.uv, cw, ch, 2, offsets[1], h + 1 >> 1, (w + 1 >> 1) * 2, 128);
    } catch {
    }
    return this.#counted(b, ok, b.width * b.height + cw * ch * 2, t);
  }
  #counted(b, ok, bytes, t) {
    if (ok) {
      this.#stats.uploads++;
      this.#stats.uploadBytes += bytes;
      this.#stats.uploadMs += now2() - t;
    } else {
      if (!this.#stats.uploadFailed++) this.#log(`[host] va: an exported surface's resources (${b.y}, ${b.uv}) could not be filled: no renderer, or the resources are gone (the app gets an export error or a stale picture)`);
      b.pic = -1;
    }
    return ok;
  }
  /** @internal VaHost.reference: the CPU conversion of the picture drawn on the GPU into a BGRX resource now (VaOptions.verify). */
  reference(resource) {
    for (const b of this.#bound.values()) {
      if (!b.rgb || b.y !== resource || !b.ref) continue;
      const { data, width, height, conv } = b.ref, l = nv12Layout(width, height), out = new Uint8Array(b.width * b.height * 4);
      nv12ToBgrx(data, width, height, l.pitch, l.offsets[1], out, b.width, b.height, conv);
      return { width: b.width, height: b.height, data: out };
    }
    return null;
  }
  /** @internal for VaHost: whether 4K is offered */
  set big(v) {
    this.#big = v;
  }
  /** @internal test hook (VaHost.inject): now on every context, or after every `every` pictures, `count` times. */
  inject(what, count, every) {
    this.#enc?.inject(what, count, every);
    if (!what) this.#injections = [];
    else if (every > 0) this.#injections.push({ what, every, left: count, n: 0 });
    else if (what !== "fail") for (const c of this.#ctxs.values()) this.#inject(c, what);
  }
  #inject(c, what) {
    this.#unpark(c);
    const dec = c.decoder;
    if (!dec) return;
    if (what === "flush") return this.#hold(c, true);
    try {
      dec.close();
    } catch {
    }
    const e = new Error(what === "reclaim" ? "Codec reclaimed due to inactivity (test)." : "Decoding error (test).");
    e.name = what === "reclaim" ? "QuotaExceededError" : "EncodingError";
    this.#failed(c, dec, e);
  }
};
var VaHost = class {
  /** Resolves once the host listens. */
  ready;
  #opts;
  #log;
  #listener;
  #conns = /* @__PURE__ */ new Set();
  #sessions = /* @__PURE__ */ new Set();
  #status = { state: "idle", profiles: [], hardware: null, support: {}, broken: [], encode: [], encodeModes: {}, error: null };
  #probe;
  #big = false;
  #shared = {
    stats: {
      connections: 0,
      opened: 0,
      bytesIn: 0,
      bytesOut: 0,
      decoders: 0,
      pictures: 0,
      hidden: 0,
      frames: 0,
      readbacks: 0,
      bytesRead: 0,
      showExisting: 0,
      failed: 0,
      errors: 0,
      reclaims: 0,
      flushes: 0,
      replays: 0,
      replayed: 0,
      restarts: 0,
      holdFires: 0,
      fillers: 0,
      dropped: 0,
      modeSwitches: 0,
      fallbacks: 0,
      exports: 0,
      exported: 0,
      uploads: 0,
      uploadBytes: 0,
      uploadMs: 0,
      uploadFailed: 0,
      puts: 0,
      putBytes: 0,
      gpuUploads: 0,
      gpuUploadMs: 0,
      cpuConversions: 0,
      cpuConversionMs: 0,
      gpuFallbacks: {},
      copies: 0,
      copyMs: 0,
      framesHeld: 0,
      framesHeldPeak: 0,
      framesEvicted: 0,
      contexts: [],
      encode: encodeStats()
    },
    open: /* @__PURE__ */ new Set(),
    closed: [],
    learned: /* @__PURE__ */ new Set(),
    broken: /* @__PURE__ */ new Set(),
    support: {},
    encOpen: /* @__PURE__ */ new Set(),
    encClosed: []
  };
  #stats = this.#shared.stats;
  #down = false;
  /** @internal Use createKernel({ va }). */
  constructor(vsock, opts, log, gpu, camera) {
    this.#opts = opts;
    this.#log = log;
    this.#shared.gpu = gpu;
    this.#shared.camera = camera;
    this.#listener = vsock.listen(VA_PORT, (conn) => this.#serve(conn));
    const what = `WebCodecs VideoDecoder, asked on the guest's first VA-API connection, on vsock port ${VA_PORT}; ${gpu ? "zero-copy output through virtio-gpu" : "readback only (no virtio-gpu device with 3D)"}`;
    log(`[host] va: ${what}`);
    this.ready = Promise.resolve(what);
  }
  /** idle (no guest connection yet), ready (profiles known), failed. */
  get status() {
    const broken = [...this.#shared.broken];
    return { ...this.#status, profiles: this.#status.profiles.filter((p) => !broken.includes(p)), support: { ...this.#status.support }, broken, encode: [...this.#status.encode], encodeModes: { ...this.#status.encodeModes } };
  }
  /** Streams, decoders, pictures, read-backs and errors; each context's decoder, mode, stalls and recoveries. */
  get stats() {
    const contexts = [...this.#shared.open, ...this.#shared.closed].map((c) => ({ ...c, adapter: { ...c.adapter } }));
    const encode = { ...this.#stats.encode, list: [...this.#shared.encOpen, ...this.#shared.encClosed].map((c) => ({ ...c })) };
    encode.cameraFallbacks = { ...encode.cameraFallbacks };
    return { ...this.#stats, gpuFallbacks: { ...this.#stats.gpuFallbacks }, contexts, encode, ...this.#shared.camera ? { camera: this.#shared.camera.stats() } : {} };
  }
  /**
   * @internal Test hook (VaOptions.verify): for a BGRX resource a picture
   * was drawn into on the GPU, the CPU path's conversion of that picture
   * (BGRX, the resource's size), to compare with what the compositor shows.
   */
  reference(resource) {
    for (const s of this.#sessions) {
      const r = s.reference(resource);
      if (r) return r;
    }
    return null;
  }
  /**
   * @internal Test hook: change the options for contexts made from now on
   * (mode, holdExtra, hardwareAcceleration), and forget which profiles'
   * decoders disagreed with the model.
   */
  setOptions(o) {
    Object.assign(this.#opts, o);
    this.#shared.learned.clear();
  }
  /** Ask WebCodecs now which profiles it decodes, as the guest's first connection would. */
  load() {
    return this.#support();
  }
  /**
   * @internal Test hook: every decoder as if the browser reclaimed it
   * ("reclaim"), it failed ("error") or held its picture ("flush"), or a
   * picture fails ("fail": decoded, its output dropped). Now on every
   * stream (not "fail"), or with `every` after every that many pictures
   * of each stream, now and later ones, `count` times (default always).
   * null clears them.
   */
  inject(what, opts = {}) {
    const count = opts.count ?? Infinity, every = opts.every ?? 0;
    if (!what) this.#injections = [];
    else if (every > 0) this.#injections.push({ what, every, count });
    for (const s of this.#sessions) s.inject(what, count, every);
  }
  /** for streams opened later */
  #injections = [];
  #support() {
    this.#probe ??= (async () => {
      const wc = webCodecs();
      try {
        if (!wc) throw new Error("no VideoDecoder");
        const hw = this.#opts.hardwareAcceleration ?? "no-preference";
        const ask = (cfg, w, h, a) => wc.VideoDecoder.isConfigSupported({ ...cfg, codedWidth: w, codedHeight: h, optimizeForLatency: true, hardwareAcceleration: a }).then((s) => !!s.supported, () => false);
        const encoders = probeEncoders(encWebCodecs(), hw);
        const res = await Promise.all(CODECS.map(async (k) => {
          let a = null;
          try {
            a = k.create({ width: 1920, height: 1080, log: () => {
            }, conservative: false, holdExtra: 0 });
          } catch {
          }
          const cfgs = a?.probe ? Array.from({ length: a.variants ?? 1 }, (_, i) => a.probe(i)) : [{ codec: k.probe }];
          const any = async (w, h, acc) => (await Promise.all(cfgs.map((c) => ask(c, w, h, acc)))).some(Boolean);
          const [hd, uhd, hard, soft] = await Promise.all([any(1920, 1080, hw), any(3840, 2160, hw), any(1920, 1080, "prefer-hardware"), any(1920, 1080, "prefer-software")]);
          return { k, hd: hd && !!a, uhd, hard, soft };
        }));
        const offered = res.filter((r) => r.hd);
        this.#big = offered.length > 0 && offered.every((r) => r.uhd);
        const support = {};
        for (const r of res) support[r.k.profile] = { hardware: r.hard, software: r.soft };
        this.#shared.support = support;
        const enc = await encoders;
        this.#status = { state: "ready", profiles: offered.map((r) => r.k.profile), hardware: offered.some((r) => r.hard), support, broken: [], encode: enc.profiles, encodeModes: enc.modes, error: null };
        if (enc.profiles.length) this.#log(`[host] va: WebCodecs encodes ${enc.profiles.map((p) => `${ENCODERS.find((k) => k.profile === p)?.label ?? p} (${enc.modes[p].join(", ")}${enc.support[p]?.hardware ? "; hardware offered" : ""})`).join(", ")}`);
        this.#log(`[host] va: WebCodecs decodes ${offered.length ? offered.map((r) => `${r.k.label}${r.hard ? " (hardware offered)" : ""}`).join(", ") + (this.#big ? " up to 4K" : " up to 1080p") : "none of the offered profiles"}`);
      } catch (e) {
        this.#status = { state: "failed", profiles: [], hardware: null, support: {}, broken: [], encode: [], encodeModes: {}, error: why(e) };
      }
      return this.#status;
    })();
    return this.#probe;
  }
  #serve(conn) {
    const wc = webCodecs();
    if (this.#down || !wc) {
      conn.reset();
      return;
    }
    this.#conns.add(conn);
    this.#stats.connections++;
    this.#stats.opened++;
    const writer = conn.writable.getWriter();
    const stats = this.#stats;
    let broken = false;
    const fail = (what, e) => {
      if (broken) return;
      broken = true;
      if (!this.#down) this.#log(`[host] va: ${what}: ${why(e)}`);
      conn.reset();
    };
    let last = Promise.resolve();
    const send = (bytes) => {
      stats.bytesOut += bytes.length;
      last = writer.write(bytes);
      last.catch((e) => fail("a write to the guest failed", e));
    };
    const session = new VaSession(wc, send, () => this.#support().then(() => (session.big = this.#big, this.status)), this.#opts, this.#shared, this.#log);
    this.#sessions.add(session);
    for (const j of this.#injections) session.inject(j.what, j.count, j.every);
    const run = async () => {
      const reader = conn.readable.getReader();
      for (; ; ) {
        const { value, done } = await reader.read();
        if (done) break;
        stats.bytesIn += value.length;
        try {
          session.feed(value);
        } catch (e) {
          session.lost(why(e));
          await last.catch(() => {
          });
          throw e;
        }
      }
    };
    run().catch((e) => fail("the stream ended", e)).finally(() => {
      session.close();
      this.#sessions.delete(session);
      if (!broken) writer.close().catch(() => {
      });
      this.#conns.delete(conn);
      this.#stats.connections--;
    });
  }
  /** @internal The kernel exited. */
  shutdown() {
    this.#down = true;
    this.#listener?.close();
    for (const c of this.#conns) c.reset();
  }
};

// src/simd.ts
var simdWasm = new Uint8Array([
  0,
  97,
  115,
  109,
  1,
  0,
  0,
  0,
  1,
  14,
  3,
  96,
  1,
  127,
  1,
  127,
  96,
  1,
  127,
  0,
  96,
  0,
  1,
  127,
  3,
  5,
  4,
  0,
  1,
  0,
  2,
  4,
  5,
  1,
  112,
  1,
  1,
  1,
  5,
  4,
  1,
  1,
  2,
  2,
  6,
  8,
  1,
  127,
  1,
  65,
  144,
  128,
  4,
  11,
  7,
  50,
  5,
  6,
  109,
  101,
  109,
  111,
  114,
  121,
  2,
  0,
  5,
  115,
  117,
  109,
  49,
  54,
  0,
  0,
  4,
  114,
  103,
  98,
  97,
  0,
  1,
  6,
  105,
  115,
  90,
  101,
  114,
  111,
  0,
  2,
  13,
  115,
  99,
  114,
  97,
  116,
  99,
  104,
  79,
  102,
  102,
  115,
  101,
  116,
  0,
  3,
  10,
  203,
  4,
  4,
  207,
  2,
  5,
  1,
  127,
  1,
  123,
  1,
  127,
  2,
  123,
  2,
  127,
  65,
  0,
  33,
  1,
  2,
  64,
  32,
  0,
  65,
  255,
  255,
  3,
  75,
  13,
  0,
  253,
  12,
  0,
  0,
  0,
  0,
  0,
  0,
  0,
  0,
  0,
  0,
  0,
  0,
  0,
  0,
  0,
  0,
  33,
  2,
  2,
  64,
  2,
  64,
  32,
  0,
  65,
  16,
  79,
  13,
  0,
  65,
  0,
  33,
  3,
  32,
  2,
  33,
  4,
  12,
  1,
  11,
  65,
  0,
  33,
  1,
  32,
  2,
  33,
  4,
  3,
  64,
  32,
  4,
  32,
  1,
  65,
  144,
  128,
  128,
  128,
  0,
  106,
  253,
  0,
  4,
  0,
  32,
  2,
  253,
  13,
  1,
  0,
  3,
  2,
  5,
  4,
  7,
  6,
  9,
  8,
  11,
  10,
  13,
  12,
  15,
  14,
  34,
  5,
  253,
  170,
  1,
  253,
  174,
  1,
  33,
  4,
  32,
  2,
  32,
  5,
  253,
  169,
  1,
  253,
  174,
  1,
  33,
  2,
  32,
  1,
  65,
  32,
  106,
  33,
  6,
  32,
  1,
  65,
  16,
  106,
  34,
  3,
  33,
  1,
  32,
  6,
  32,
  0,
  77,
  13,
  0,
  11,
  11,
  32,
  2,
  32,
  4,
  253,
  174,
  1,
  34,
  2,
  32,
  2,
  32,
  2,
  253,
  13,
  8,
  9,
  10,
  11,
  12,
  13,
  14,
  15,
  0,
  1,
  2,
  3,
  0,
  1,
  2,
  3,
  253,
  174,
  1,
  34,
  2,
  32,
  2,
  32,
  2,
  253,
  13,
  4,
  5,
  6,
  7,
  0,
  1,
  2,
  3,
  0,
  1,
  2,
  3,
  0,
  1,
  2,
  3,
  253,
  174,
  1,
  253,
  27,
  0,
  33,
  1,
  2,
  64,
  2,
  64,
  32,
  3,
  65,
  1,
  114,
  32,
  0,
  73,
  13,
  0,
  32,
  3,
  33,
  7,
  12,
  1,
  11,
  3,
  64,
  32,
  3,
  65,
  144,
  128,
  128,
  128,
  0,
  106,
  45,
  0,
  0,
  65,
  8,
  116,
  32,
  3,
  65,
  145,
  128,
  128,
  128,
  0,
  106,
  45,
  0,
  0,
  114,
  32,
  1,
  106,
  33,
  1,
  32,
  3,
  65,
  3,
  106,
  33,
  6,
  32,
  3,
  65,
  2,
  106,
  34,
  7,
  33,
  3,
  32,
  6,
  32,
  0,
  73,
  13,
  0,
  11,
  11,
  32,
  7,
  32,
  0,
  79,
  13,
  0,
  32,
  7,
  45,
  0,
  144,
  128,
  128,
  128,
  0,
  65,
  8,
  116,
  32,
  1,
  106,
  33,
  1,
  11,
  32,
  1,
  11,
  108,
  2,
  2,
  127,
  1,
  123,
  2,
  64,
  32,
  0,
  65,
  127,
  106,
  65,
  255,
  255,
  3,
  75,
  13,
  0,
  32,
  0,
  65,
  15,
  113,
  13,
  0,
  65,
  0,
  33,
  1,
  3,
  64,
  32,
  1,
  65,
  144,
  128,
  128,
  128,
  0,
  106,
  34,
  2,
  32,
  2,
  253,
  0,
  4,
  0,
  253,
  12,
  0,
  0,
  0,
  255,
  0,
  0,
  0,
  255,
  0,
  0,
  0,
  255,
  0,
  0,
  0,
  255,
  253,
  80,
  32,
  3,
  253,
  13,
  2,
  1,
  0,
  3,
  6,
  5,
  4,
  7,
  10,
  9,
  8,
  11,
  14,
  13,
  12,
  15,
  253,
  11,
  4,
  0,
  32,
  1,
  65,
  16,
  106,
  34,
  1,
  32,
  0,
  73,
  13,
  0,
  11,
  11,
  11,
  129,
  1,
  1,
  2,
  127,
  65,
  0,
  33,
  1,
  2,
  64,
  32,
  0,
  65,
  128,
  128,
  4,
  75,
  13,
  0,
  32,
  0,
  65,
  63,
  113,
  13,
  0,
  65,
  1,
  33,
  1,
  32,
  0,
  69,
  13,
  0,
  65,
  0,
  33,
  2,
  2,
  64,
  3,
  64,
  32,
  2,
  65,
  160,
  128,
  128,
  128,
  0,
  106,
  253,
  0,
  4,
  0,
  32,
  2,
  65,
  144,
  128,
  128,
  128,
  0,
  106,
  253,
  0,
  4,
  0,
  253,
  80,
  32,
  2,
  65,
  176,
  128,
  128,
  128,
  0,
  106,
  253,
  0,
  4,
  0,
  253,
  80,
  32,
  2,
  65,
  192,
  128,
  128,
  128,
  0,
  106,
  253,
  0,
  4,
  0,
  253,
  80,
  253,
  83,
  13,
  1,
  32,
  2,
  65,
  192,
  0,
  106,
  34,
  2,
  32,
  0,
  79,
  13,
  2,
  12,
  0,
  11,
  11,
  65,
  0,
  33,
  1,
  11,
  32,
  1,
  11,
  8,
  0,
  65,
  144,
  128,
  128,
  128,
  0,
  11
]);

// src/virtio-gpu.ts
var VIRTIO_GPU_F_VIRGL = 1n << 0n;
var VIRTIO_GPU_F_EDID = 1n << 1n;
var VIRTIO_GPU_F_RESOURCE_UUID = 1n << 2n;
var VIRTIO_GPU_F_RESOURCE_BLOB = 1n << 3n;
var VIRTIO_GPU_F_CONTEXT_INIT = 1n << 4n;
var GPU_CMD = {
  GET_DISPLAY_INFO: 256,
  RESOURCE_CREATE_2D: 257,
  RESOURCE_UNREF: 258,
  SET_SCANOUT: 259,
  RESOURCE_FLUSH: 260,
  TRANSFER_TO_HOST_2D: 261,
  RESOURCE_ATTACH_BACKING: 262,
  RESOURCE_DETACH_BACKING: 263,
  GET_CAPSET_INFO: 264,
  GET_CAPSET: 265,
  GET_EDID: 266,
  RESOURCE_ASSIGN_UUID: 267,
  RESOURCE_CREATE_BLOB: 268,
  SET_SCANOUT_BLOB: 269,
  CTX_CREATE: 512,
  CTX_DESTROY: 513,
  CTX_ATTACH_RESOURCE: 514,
  CTX_DETACH_RESOURCE: 515,
  RESOURCE_CREATE_3D: 516,
  TRANSFER_TO_HOST_3D: 517,
  TRANSFER_FROM_HOST_3D: 518,
  SUBMIT_3D: 519,
  RESOURCE_MAP_BLOB: 520,
  RESOURCE_UNMAP_BLOB: 521,
  UPDATE_CURSOR: 768,
  MOVE_CURSOR: 769
};
var GPU_RESP = {
  OK_NODATA: 4352,
  OK_DISPLAY_INFO: 4353,
  OK_CAPSET_INFO: 4354,
  OK_CAPSET: 4355,
  OK_EDID: 4356,
  OK_RESOURCE_UUID: 4357,
  OK_MAP_INFO: 4358,
  ERR_UNSPEC: 4608,
  ERR_OUT_OF_MEMORY: 4609,
  ERR_INVALID_SCANOUT_ID: 4610,
  ERR_INVALID_RESOURCE_ID: 4611,
  ERR_INVALID_CONTEXT_ID: 4612,
  ERR_INVALID_PARAMETER: 4613
};
var FORMATS = {
  1: [0, 1, 2],
  // B8G8R8A8_UNORM
  2: [0, 1, 2],
  // B8G8R8X8_UNORM
  3: [3, 2, 1],
  // A8R8G8B8_UNORM
  4: [3, 2, 1],
  // X8R8G8B8_UNORM
  67: [2, 1, 0],
  // R8G8B8A8_UNORM
  68: [1, 2, 3],
  // X8B8G8R8_UNORM
  121: [1, 2, 3],
  // A8B8G8R8_UNORM
  134: [2, 1, 0]
  // R8G8B8X8_UNORM
};

// src/gl-gpu.ts
var HDR = 24;
var FLAG_FENCE = 1;
var VIRGL_CAPSETS = Object.freeze([
  Object.freeze({ id: 1, version: 1, size: 308 }),
  // VIRTGPU_DRM_CAPSET_VIRGL: struct virgl_caps_v1
  Object.freeze({ id: 2, version: 2, size: 1408 })
  // VIRTGPU_DRM_CAPSET_VIRGL2: struct virgl_caps_v2
]);
function hdr(type, ctx, id) {
  const b = new Uint8Array(HDR + (type === GPU_CMD.CTX_CREATE ? 72 : 8));
  const dv = new DataView(b.buffer);
  dv.setUint32(0, type, true);
  dv.setUint32(16, ctx, true);
  if (id !== void 0) dv.setUint32(HDR, id, true);
  return b;
}
function resourceOf(dv) {
  switch (dv.getUint32(0, true)) {
    case GPU_CMD.TRANSFER_TO_HOST_3D:
    case GPU_CMD.TRANSFER_FROM_HOST_3D:
      return dv.byteLength >= HDR + 36 ? dv.getUint32(HDR + 32, true) : 0;
    case GPU_CMD.SET_SCANOUT:
      return dv.byteLength >= HDR + 24 ? dv.getUint32(HDR + 20, true) : 0;
    case GPU_CMD.RESOURCE_FLUSH:
      return dv.byteLength >= HDR + 20 ? dv.getUint32(HDR + 16, true) : 0;
    case GPU_CMD.RESOURCE_CREATE_3D:
    case GPU_CMD.RESOURCE_UNREF:
    case GPU_CMD.CTX_ATTACH_RESOURCE:
    case GPU_CMD.CTX_DETACH_RESOURCE:
      return dv.byteLength >= HDR + 4 ? dv.getUint32(HDR, true) : 0;
    default:
      return 0;
  }
}
var CMD_NAMES = new Map(Object.entries(GPU_CMD).map(([k, v]) => [v, k]));
var BLIT_OPAQUE = 1;
var BLIT_FLIP_Y = 2;
var RGBA8_TEXELS = /* @__PURE__ */ new Set([1, 2, 67, 134]);
var RENEW_RETRY_MS = 1e3;
var GpuRenderer = class {
  /** The capsets and the format table once the renderer is up (after start()); rejects if it cannot be. */
  init;
  stats = { commands: 0, fenced: 0, parks: 0, parkedMs: 0, presents: 0, reads: 0, images: 0, errors: 0, glErrors: 0, lastError: "", contextLost: false, losses: 0, renewals: 0 };
  /** A new frame was presented, or the scanout changed. */
  onFrame;
  #load;
  #renew;
  #started = false;
  #failed = false;
  /** The WebGL2 context was lost (webglcontextlost, or isContextLost()) and no new renderer is up yet. */
  #lost = false;
  /** The capsets the guest got (from the first renderer): a new renderer's are compared with them. */
  #capsets = [];
  /** The current core's lost listener. */
  #listening = null;
  /** Ids the guest still holds from a lost renderer: commands naming them fail, or are dropped. */
  #staleContexts = /* @__PURE__ */ new Set();
  #staleResources = /* @__PURE__ */ new Set();
  /** Contexts of a lost renderer that never submitted: made again in the next one. */
  #idle = /* @__PURE__ */ new Set();
  /** Contexts that submitted commands (they hold objects in the renderer). */
  #submitted = /* @__PURE__ */ new Set();
  /** The current core's glErrors() as of the last submit. */
  #glErrorsSeen = 0;
  #renewFailedAt = -Infinity;
  /** Error lines: when the last was logged, and how many were left out since. */
  #errorLogAt = -Infinity;
  #errorsUnlogged = 0;
  #settle;
  #core = null;
  #queue = [];
  #strict;
  #log;
  #contexts = /* @__PURE__ */ new Set();
  #resources = /* @__PURE__ */ new Set();
  #scanout = null;
  #bitmap = null;
  #drawn = -1;
  /** The fence after the last presented frame: fenced answers wait for it (not strict). */
  #hold = 0;
  /** Fences known done although WebGL may not say so yet: those before a readback. */
  #floor = 0;
  #waits = [];
  #polling = false;
  #rounds = 0;
  #wake = null;
  /**
   * `load` gives the module's helpers and its WebGL2 context: called once,
   * on start() (the device side's first 3D use, or at once for a renderer
   * loaded before boot), or on the first command.
   */
  constructor(load, opts = {}) {
    this.#load = load;
    this.#renew = opts.renew;
    this.#strict = !!opts.strictWaits;
    this.#log = opts.log ?? (() => {
    });
    const core = new Promise((resolve, reject) => this.#settle = { resolve, reject });
    this.init = core.then((c) => {
      const capsets = [];
      for (const { id, version, size } of VIRGL_CAPSETS) {
        const cs = c.gpu.capset(id);
        if (!cs || cs.version !== version || cs.data.length !== size)
          throw new Error(`the renderer's capset ${id} is ${cs ? `version ${cs.version}, ${cs.data.length} bytes` : "missing"}, not version ${version}, ${size} bytes as offered (VIRGL_CAPSETS in js/core/gl-gpu.ts and KW_VGPU_CAPSET* in gl/wasm/kw_virgl.h must match the module's virglrenderer)`);
        capsets.push({ id, version, data: cs.data });
      }
      const formats = new Uint32Array(512);
      for (let f = 0; f < formats.length; f++) formats[f] = c.gpu.format(f);
      this.#capsets = capsets;
      this.#attach(c);
      const q = this.#queue ?? [];
      this.#queue = null;
      for (const { req, done } of q) {
        const r = this.#run(req);
        done?.(r);
      }
      return { capsets, formats };
    });
    this.init.catch((e) => {
      this.#failed = true;
      const q = this.#queue ?? [];
      this.#queue = null;
      for (const { done } of q) done?.({ code: GPU_RESP.ERR_UNSPEC });
      this.stats.lastError = `no renderer, every 3D command fails: ${e?.message ?? e}`;
      this.#log(`[gl] virtio-gpu: no renderer: ${e?.message ?? e}`);
    });
  }
  /** Load the renderer now, if that has not started (the guest's first 3D use). */
  start() {
    if (this.#started) return;
    this.#started = true;
    let p;
    try {
      p = this.#load();
    } catch (e) {
      p = Promise.reject(e);
    }
    p.then(this.#settle.resolve, this.#settle.reject);
  }
  /** start() was called: the renderer is loaded, loading, or failed. */
  get started() {
    return this.#started;
  }
  /** Run a command and answer (after the commands before it). */
  call(req) {
    this.start();
    this.#maybeRenew(req);
    if (this.#queue) {
      const q = this.#queue;
      return new Promise((resolve) => q.push({ req, done: (r) => void Promise.resolve(r).then(resolve) }));
    }
    if (!this.#core) return { code: GPU_RESP.ERR_UNSPEC };
    return this.#run(req);
  }
  /** Run a command, no answer. */
  post(req) {
    this.start();
    this.#maybeRenew(req);
    if (this.#queue) this.#queue.push({ req });
    else if (this.#core) void this.#run(req);
  }
  /** The module's heap for a transfer's packed bytes (inline), valid until the next command. */
  buffer(n) {
    return this.#core ? this.#core.gpu.buffer(n) : new Uint8Array(n);
  }
  /** The device reset: destroy the guest's contexts and resources. */
  reset() {
    const c = this.#core;
    if (this.#queue) this.#queue.length = 0;
    this.#setScanout(null);
    for (const w of this.#waits) w.resolve();
    this.#waits = [];
    this.#hold = 0;
    this.#staleContexts.clear();
    this.#staleResources.clear();
    this.#idle.clear();
    this.#submitted.clear();
    if (c && !this.#lost) {
      for (const id of this.#resources) c.gpu.command(hdr(GPU_CMD.RESOURCE_UNREF, 0, id));
      for (const ctx of this.#contexts) c.gpu.command(hdr(GPU_CMD.CTX_DESTROY, ctx));
    }
    this.#resources.clear();
    this.#contexts.clear();
  }
  /** The scanout (a 3D resource on it) and how many frames it got, or null. */
  get scanout() {
    return this.#scanout && { ...this.#scanout };
  }
  /**
   * Draw the scanout's latest frame into a 2D context at (0, 0), its size
   * (the canvas should be the scanout's size). True if it drew a frame it
   * had not drawn before, false if there is nothing new, null if no 3D
   * resource is on the scanout (show frame() or the display instead).
   * The frame stays until the next one, so `force` draws it again.
   */
  drawFrame(ctx, force = false) {
    const s = this.#scanout;
    if (!s) return null;
    if (!this.#bitmap || !force && this.#drawn === s.seq) return false;
    ctx.drawImage(this.#bitmap, 0, 0);
    this.#drawn = s.seq;
    return true;
  }
  /** The scanout as RGBA, read back from the GPU (for screenshots, not every frame), or null. */
  frame(out) {
    const s = this.#scanout, c = this.#core;
    if (!s || !c) return null;
    const info = c.gpu.info(s.resource);
    const order = info && FORMATS[info.format];
    if (!order) return null;
    const px = c.gpu.read(s.resource, s.x, s.y, s.width, s.height, 4);
    if (!px) return null;
    const n = s.width * s.height;
    const data = out && out.length === n * 4 ? out : new Uint8ClampedArray(n * 4);
    for (let i = 0, o = 0; i < n * 4; i += 4, o += 4) {
      data[o] = px[i + order[2]];
      data[o + 1] = px[i + order[1]];
      data[o + 2] = px[i + order[0]];
      data[o + 3] = 255;
    }
    return { width: s.width, height: s.height, data };
  }
  /**
   * A resource's GL texture in the renderer's context, for host code that
   * composes guest buffers (a client's dmabuf: DRM_IOCTL_VIRTGPU_RESOURCE_INFO
   * gives its resource id): null if there is no such resource. Use it on
   * this thread, in `gl`, and do not change its parameters or delete it.
   */
  texture(resource) {
    const c = this.#lost ? null : this.#core;
    const i = c?.gpu.info(resource);
    return c && i ? { gl: c.gl, ...i, alpha: i.alpha ?? false } : null;
  }
  /**
   * A resource's picture as an ImageBitmap, for a compositor on the page
   * (a guest client's dmabuf: DRM_IOCTL_VIRTGPU_RESOURCE_INFO gives the
   * resource id; textures do not cross WebGL contexts, images do). Row 0
   * is the picture's top row as the guest lays it out (VIRGL_RESOURCE_Y_0_TOP
   * resources included), unless `flipY`; colour and alpha as the client
   * rendered them, premultiplied (Wayland's ARGB, and what a 2D canvas's
   * drawImage() takes from an ImageBitmap), or opaque (`opaque`, by default
   * for a format without alpha). No readback: the module blits the texture
   * into the renderer's drawing buffer (vrend's state handled as for the
   * scanout) and takes it with transferToImageBitmap(), so the image holds
   * what the guest's commands before this call drew, now; later rendering
   * does not change it. The image is the caller's: close() it when drawn.
   *
   * Null for an unknown id, a resource without a texture (a buffer), an
   * empty rectangle, or no renderer; a promise while the renderer is
   * still loading (it waits for it; the guest made no 3D resource before
   * the renderer could run its commands, so nothing waits otherwise). It
   * never loads the renderer: before the guest's first 3D use there is no
   * resource. The drawing buffer is resized to the image (the scanout's
   * next present resizes it back; its frame is already an ImageBitmap).
   */
  image(resource, opts = {}) {
    if (this.#core) return this.#image(this.#core, resource, opts);
    if (!this.#started || this.#failed) return null;
    return this.init.then(() => this.#image(this.#core, resource, opts), () => null);
  }
  /**
   * Host pixels into a guest 2D texture resource (level 0, the box x, y,
   * width x height; rows from the top as the guest lays them out), after
   * every command before it: a TRANSFER_TO_HOST_3D in no guest context,
   * which vrend runs as any upload. For host code that fills a resource a
   * guest program made and exported (guest VA-API's surfaces, va.ts): its
   * importers sample what the guest's commands after this one see. `fill`
   * writes the rows, tightly packed (width x the format's bytes per
   * texel), into the buffer it gets (the module's heap: one copy). False,
   * with nothing written, for no renderer (not loaded, failed, lost), an
   * unknown resource or a buffer, or a format the module cannot pack.
   */
  write(resource, box, fill) {
    const c = this.#core;
    if (!c || this.#lost || this.#queue) return false;
    const i = c.gpu.info(resource);
    const blk = i?.texture ? c.gpu.format(i.format) : 0;
    if (!i || (blk & 65535) !== 257 || box.x < 0 || box.y < 0 || !(box.width > 0 && box.height > 0) || box.x + box.width > i.width || box.y + box.height > i.height) return false;
    const stride = box.width * (blk >>> 16), n = stride * box.height;
    const cmd = new Uint8Array(HDR + 48), dv = new DataView(cmd.buffer);
    dv.setUint32(0, GPU_CMD.TRANSFER_TO_HOST_3D, true);
    dv.setUint32(HDR, box.x, true);
    dv.setUint32(HDR + 4, box.y, true);
    dv.setUint32(HDR + 12, box.width, true);
    dv.setUint32(HDR + 16, box.height, true);
    dv.setUint32(HDR + 20, 1, true);
    dv.setUint32(HDR + 32, resource, true);
    dv.setUint32(HDR + 40, stride, true);
    dv.setUint32(HDR + 44, n, true);
    const buf = c.gpu.buffer(n);
    fill(buf);
    const r = this.#run({ cmd, data: buf });
    return !(r instanceof Promise) && r.code === 0;
  }
  /**
   * A VideoFrame (or another TexImageSource) drawn into a guest 2D texture
   * resource on the GPU: texSubImage2D of its visible picture, top left,
   * cropped to width x height, in the renderer's context (GPU to GPU for a
   * hardware frame in Chromium; the browser converts YUV to RGB by the
   * frame's colour space, with no colour management). For guest VA-API's
   * video processing (va.ts), as write() is: what the guest's commands
   * after it see. Only formats this build stores as RGBA8 texels in RGBA
   * order (B8G8R8X8/A8 are swizzled on transfer, R8G8B8X8/A8 as they are).
   * The pixel-store state, the unpack buffer and the active unit's 2D
   * binding are restored; a GL error is asked for (and so cleared) on the
   * first uploads and then one in 64. Null when done,
   * else why not.
   */
  #videos = 0;
  video(resource, frame, width, height) {
    const c = this.#core;
    if (!c || this.#lost || this.#queue) return "no renderer";
    const gl = c.gl;
    if (gl.isContextLost()) {
      this.#loseContext();
      return "the WebGL2 context is lost";
    }
    const i = c.gpu.info(resource);
    if (!i?.texture) return "no such texture";
    if (!RGBA8_TEXELS.has(i.format)) return `format ${i.format}`;
    const w = Math.min(width, i.width), h = Math.min(height, i.height);
    if (!(w > 0 && h > 0)) return "empty";
    const P = gl;
    const saved = [P.UNPACK_FLIP_Y_WEBGL, P.UNPACK_PREMULTIPLY_ALPHA_WEBGL, P.UNPACK_COLORSPACE_CONVERSION_WEBGL, P.UNPACK_ROW_LENGTH, P.UNPACK_SKIP_PIXELS, P.UNPACK_SKIP_ROWS, P.UNPACK_ALIGNMENT].map((k) => [k, gl.getParameter(k)]);
    const tex = gl.getParameter(gl.TEXTURE_BINDING_2D), pbo = gl.getParameter(gl.PIXEL_UNPACK_BUFFER_BINDING);
    let err = null;
    try {
      if (pbo) gl.bindBuffer(gl.PIXEL_UNPACK_BUFFER, null);
      gl.bindTexture(gl.TEXTURE_2D, i.texture);
      gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, i.yTop);
      gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, false);
      gl.pixelStorei(gl.UNPACK_COLORSPACE_CONVERSION_WEBGL, gl.NONE);
      gl.pixelStorei(gl.UNPACK_ROW_LENGTH, 0);
      gl.pixelStorei(gl.UNPACK_SKIP_PIXELS, 0);
      gl.pixelStorei(gl.UNPACK_SKIP_ROWS, 0);
      gl.pixelStorei(gl.UNPACK_ALIGNMENT, 4);
      gl.texSubImage2D(gl.TEXTURE_2D, 0, 0, i.yTop ? i.height - h : 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, frame);
      const n = this.#videos++;
      if (n < 8 || n % 64 === 0) {
        const e = gl.getError();
        if (e) err = `GL error 0x${e.toString(16)}`;
      }
    } catch (e) {
      err = `texSubImage2D: ${e?.name ?? "Error"}: ${e?.message ?? e}`;
    } finally {
      for (const [k, v] of saved) gl.pixelStorei(k, v);
      gl.bindTexture(gl.TEXTURE_2D, tex);
      if (pbo) gl.bindBuffer(gl.PIXEL_UNPACK_BUFFER, pbo);
    }
    return err;
  }
  /** A guest texture resource's texels read back (the box, rows from the top, the guest's layout), or null. */
  read(resource, box) {
    const c = this.#core;
    if (!c || this.#lost || this.#queue) return null;
    const i = c.gpu.info(resource);
    const blk = i?.texture ? c.gpu.format(i.format) : 0;
    if (!i || (blk & 65535) !== 257 || box.x < 0 || box.y < 0 || !(box.width > 0 && box.height > 0) || box.x + box.width > i.width || box.y + box.height > i.height) return null;
    this.stats.reads++;
    return c.gpu.read(resource, box.x, box.y, box.width, box.height, blk >>> 16);
  }
  #image(c, resource, opts) {
    if (this.#lost) return null;
    const i = c.gpu.info(resource);
    const canvas = c.gl.canvas;
    if (!i?.texture || !c.gpu.blit || typeof canvas.transferToImageBitmap !== "function") return null;
    const x = Math.max(0, Math.floor(opts.x ?? 0)), y = Math.max(0, Math.floor(opts.y ?? 0));
    const w = Math.min(Math.floor(opts.width ?? i.width), i.width - x), h = Math.min(Math.floor(opts.height ?? i.height), i.height - y);
    if (!(w > 0 && h > 0)) return null;
    if (canvas.width !== w || canvas.height !== h) {
      canvas.width = w;
      canvas.height = h;
    }
    if (c.gl.drawingBufferWidth !== w || c.gl.drawingBufferHeight !== h) {
      this.#log(`[gl] virtio-gpu: no ${w}x${h} drawing buffer for resource ${resource} (got ${c.gl.drawingBufferWidth}x${c.gl.drawingBufferHeight})`);
      return null;
    }
    const flags = (opts.opaque ?? !i.alpha ? BLIT_OPAQUE : 0) | (opts.flipY ? BLIT_FLIP_Y : 0);
    if (c.gpu.blit(resource, x, y, w, h, flags) < 0) return null;
    this.stats.images++;
    return canvas.transferToImageBitmap();
  }
  #run(req) {
    const c = this.#core;
    const dv = new DataView(req.cmd.buffer, req.cmd.byteOffset, req.cmd.byteLength);
    const type = dv.getUint32(0, true);
    const fenced = (dv.getUint32(4, true) & FLAG_FENCE) !== 0;
    this.stats.commands++;
    if (!this.#lost && c.gl.isContextLost()) this.#loseContext();
    if (this.#lost || this.#staleContexts.size || this.#staleResources.size || this.#idle.size) {
      const r = this.#stale(dv, type);
      if (r) return r;
    }
    let code = 0, data;
    switch (type) {
      case GPU_CMD.SET_SCANOUT: {
        const id = dv.getUint32(HDR + 20, true);
        const w = dv.getUint32(HDR + 8, true), h = dv.getUint32(HDR + 12, true);
        this.#setScanout(id && w && h ? { resource: id, x: dv.getUint32(HDR, true), y: dv.getUint32(HDR + 4, true), width: w, height: h } : null);
        break;
      }
      case GPU_CMD.RESOURCE_FLUSH:
        if (this.#scanout?.resource === dv.getUint32(HDR + 16, true)) this.#present();
        break;
      case GPU_CMD.TRANSFER_FROM_HOST_3D: {
        const n = req.readLen ?? 0;
        code = c.gpu.command(req.cmd, c.gpu.buffer(n));
        if (!code) data = c.gpu.buffer(n).slice();
        this.stats.reads++;
        break;
      }
      default:
        if (type === GPU_CMD.SUBMIT_3D) this.#submitted.add(dv.getUint32(16, true));
        code = c.gpu.command(req.cmd, req.data);
        if (type === GPU_CMD.SUBMIT_3D && c.gpu.glErrors) {
          const n = c.gpu.glErrors();
          this.stats.glErrors += n - this.#glErrorsSeen >>> 0;
          this.#glErrorsSeen = n;
        }
        if (!code) {
          if (type === GPU_CMD.RESOURCE_CREATE_3D) this.#resources.add(dv.getUint32(HDR, true));
          else if (type === GPU_CMD.RESOURCE_UNREF) {
            this.#resources.delete(dv.getUint32(HDR, true));
            if (this.#scanout?.resource === dv.getUint32(HDR, true)) this.#setScanout(null);
          } else if (type === GPU_CMD.CTX_CREATE) this.#contexts.add(dv.getUint32(16, true));
          else if (type === GPU_CMD.CTX_DESTROY) {
            this.#contexts.delete(dv.getUint32(16, true));
            this.#submitted.delete(dv.getUint32(16, true));
          }
        }
    }
    if (code) return this.#refused(dv, code, "the renderer refused it (the [gl] virgl: lines before this one have its reason)", true);
    if (!fenced) return { code, data };
    return this.#fence(type, { code, data });
  }
  /**
   * A fenced command ran: answer it (the fence signal) now or once the GPU
   * work it should wait for is done. The guest shares no memory with the
   * GPU: what it reads comes in a TRANSFER_FROM_HOST_3D answer, read with
   * glReadPixels or getBufferSubData after everything before it, and what
   * it writes goes in with TRANSFER_TO_HOST_3D, ordered after everything
   * before it; a query's result reads as pending until written (patch 12)
   * and Mesa reads it again. So an early fence signal decides only how far
   * the guest runs ahead of the GPU.
   */
  #fence(type, reply) {
    const c = this.#core;
    this.stats.fenced++;
    const seq = c.gpu.fence();
    if (type === GPU_CMD.TRANSFER_FROM_HOST_3D) {
      this.#floor = seq;
      if (!this.#strict) return reply;
    }
    const need = this.#strict ? seq : this.#hold;
    if (!need || !this.#waits.length && this.#done(need)) return reply;
    this.stats.parks++;
    return new Promise((resolve) => {
      this.#waits.push({ need, since: performance.now(), resolve: () => resolve(reply) });
      if (!this.#polling) {
        this.#polling = true;
        this.#rounds = 0;
        this.#later();
      }
    });
  }
  /**
   * A command that failed: counted, kept as stats.lastError, and logged at
   * most once a second (a client whose context is in error fails every
   * command; the guest's kernel logs each, rate-limited, as "response
   * 0x1200 (command 0x207)").
   */
  #refused(dv, code, why2, log) {
    const type = dv.getUint32(0, true), ctx = dv.getUint32(16, true);
    const res = type === GPU_CMD.TRANSFER_TO_HOST_3D || type === GPU_CMD.TRANSFER_FROM_HOST_3D ? dv.getUint32(HDR + 32, true) : type !== GPU_CMD.SUBMIT_3D && type !== GPU_CMD.CTX_CREATE && type !== GPU_CMD.CTX_DESTROY && dv.byteLength >= HDR + 4 ? dv.getUint32(HDR, true) : 0;
    const name = CMD_NAMES.get(type) ?? `command 0x${type.toString(16)}`;
    this.stats.errors++;
    this.stats.lastError = `${name}${ctx ? ` ctx ${ctx}` : ""}${res ? ` resource ${res}` : ""}: 0x${code.toString(16)}, ${why2}`;
    if (log) {
      const now3 = performance.now();
      if (now3 - this.#errorLogAt >= 1e3) {
        this.#log(`[gl] virtio-gpu: ${this.stats.lastError}${this.#errorsUnlogged ? ` (${this.#errorsUnlogged} more failed since the last line)` : ""}`);
        this.#errorLogAt = now3;
        this.#errorsUnlogged = 0;
      } else this.#errorsUnlogged++;
    }
    return { code };
  }
  /** A core is the current one: listen for its context's loss. */
  #attach(c) {
    this.#core = c;
    this.#glErrorsSeen = c.gpu.glErrors?.() ?? 0;
    this.#listening?.abort();
    const ac = new AbortController();
    this.#listening = ac;
    c.gl.canvas.addEventListener?.("webglcontextlost", (e) => {
      e.preventDefault();
      if (this.#core === c) this.#loseContext();
    }, { signal: ac.signal });
  }
  /**
   * The WebGL2 context is gone, and with it every object of the renderer:
   * the guest's contexts and resources cannot be had back (a restored
   * context is a new, empty one; the guest's Mesa keeps no copy of what it
   * made, and virtio-gpu has no way to tell the guest its GPU objects are
   * gone). Say so once, answer 3D commands at once without a GL call (#stale:
   * failed, or OK where nothing is left to do), and let waits for GPU work
   * end now, so no guest program hangs on a fence. What the guest holds
   * becomes stale; contexts that never submitted are made again in the
   * next renderer (#renewed), which the guest's next new GL context asks for.
   */
  #loseContext() {
    if (this.#lost) return;
    this.#lost = true;
    this.stats.contextLost = true;
    this.stats.losses++;
    this.#log(`[gl] virtio-gpu: the WebGL2 context was lost (the browser dropped it: memory pressure, a GPU reset, the GPU process ended); every GL object of the guest went with it, so the GL programs running now fail (the guest's kernel logs "response 0x1200") and must be restarted; ` + (this.#renew ? "the next GL program gets a new renderer" : "reload the page for a new renderer"));
    this.stats.lastError = "the WebGL2 context was lost";
    this.#hold = 0;
    for (const w of this.#waits) w.resolve();
    this.#waits = [];
    this.#setScanout(null);
    for (const ctx of this.#contexts) (this.#submitted.has(ctx) ? this.#staleContexts : this.#idle).add(ctx);
    for (const id of this.#resources) this.#staleResources.add(id);
    this.#contexts.clear();
    this.#resources.clear();
    this.#submitted.clear();
  }
  /**
   * A command while the context is lost, or one that names what a lost
   * renderer had: its answer (at once), or null to run it. Destroy, unref,
   * detach, scanout and flush of stale ids are dropped (OK: nothing is
   * left); everything else naming them fails, and while no renderer is up
   * every command fails but those.
   */
  #stale(dv, type) {
    const lost = this.#lost;
    const ctx = dv.byteLength >= HDR ? dv.getUint32(16, true) : 0, res = resourceOf(dv);
    const sc = !!ctx && this.#staleContexts.has(ctx), sr = !!res && this.#staleResources.has(res);
    const ok = { code: 0 };
    switch (type) {
      case GPU_CMD.CTX_CREATE:
        this.#staleContexts.delete(ctx);
        this.#idle.delete(ctx);
        if (!lost) return null;
        this.#staleContexts.add(ctx);
        break;
      case GPU_CMD.CTX_DESTROY:
        if (!lost && !sc && !this.#idle.has(ctx)) return null;
        this.#staleContexts.delete(ctx);
        this.#idle.delete(ctx);
        return ok;
      case GPU_CMD.RESOURCE_CREATE_3D:
        this.#staleResources.delete(res);
        if (!lost) return null;
        this.#staleResources.add(res);
        break;
      case GPU_CMD.RESOURCE_UNREF:
        if (!lost && !sr) return null;
        this.#staleResources.delete(res);
        if (this.#scanout?.resource === res) this.#setScanout(null);
        return ok;
      case GPU_CMD.CTX_DETACH_RESOURCE:
        return lost || sc || sr ? ok : null;
      case GPU_CMD.SET_SCANOUT:
      case GPU_CMD.RESOURCE_FLUSH:
        if (!lost && !sr) return null;
        if (type === GPU_CMD.SET_SCANOUT) this.#setScanout(null);
        return ok;
      case GPU_CMD.SUBMIT_3D:
        if (lost && this.#idle.delete(ctx)) this.#staleContexts.add(ctx);
        if (!lost && !sc && !sr) return null;
        break;
      default:
        if (!lost && !sc && !sr) return null;
    }
    if (lost) {
      this.stats.errors++;
      return { code: GPU_RESP.ERR_UNSPEC };
    }
    return this.#refused(dv, GPU_RESP.ERR_UNSPEC, `its ${sc ? "context" : "resource"} was in a WebGL2 context that was lost: restart the program`, true);
  }
  /**
   * While the context is lost, the guest's next new GL context (CTX_CREATE
   * of an id that is not stale) asks for a new renderer (`renew`): commands
   * queue until it is up (#renewed) or failed (#renewFailed).
   */
  #maybeRenew(req) {
    const c = this.#core;
    if (this.#queue || !c || !this.#renew) return;
    if (!this.#lost && c.gl.isContextLost()) this.#loseContext();
    if (!this.#lost) return;
    const dv = new DataView(req.cmd.buffer, req.cmd.byteOffset, req.cmd.byteLength);
    if (dv.byteLength < HDR || dv.getUint32(0, true) !== GPU_CMD.CTX_CREATE || this.#staleContexts.has(dv.getUint32(16, true))) return;
    if (performance.now() - this.#renewFailedAt < RENEW_RETRY_MS) return;
    this.#queue = [];
    this.#log("[gl] virtio-gpu: a new GL context after the WebGL2 context was lost: making a new renderer");
    let p;
    try {
      p = this.#renew();
    } catch (e) {
      p = Promise.reject(e);
    }
    p.then((c2) => this.#renewed(c2), (e) => this.#renewFailed(e));
  }
  /** The new renderer is up: make the idle contexts again, and run what queued. */
  #renewed(c) {
    if (c === this.#core || c.gl.isContextLost()) return this.#renewFailed(new Error("the new WebGL2 context is lost too"));
    for (const { id, version, data } of this.#capsets) {
      const cs = c.gpu.capset(id);
      if (!cs || cs.version !== version || cs.data.length !== data.length) return this.#renewFailed(new Error(`the new renderer's capset ${id} differs in version or size from the one the guest has`));
      if (cs.data.some((b, i) => b !== data[i]))
        this.#log(`[gl] virtio-gpu: the new WebGL2 context's capset ${id} differs from the one the guest's kernel cached (another GPU?): programs may use features it lacks`);
    }
    this.#attach(c);
    this.#lost = false;
    this.stats.contextLost = false;
    this.stats.renewals++;
    this.stats.lastError = "";
    this.#floor = 0;
    this.#hold = 0;
    for (const ctx of this.#idle) if (!c.gpu.command(hdr(GPU_CMD.CTX_CREATE, ctx))) this.#contexts.add(ctx);
    this.#idle.clear();
    this.#log(`[gl] virtio-gpu: a new renderer is up after the loss (${this.stats.renewals} so far); ${this.#staleContexts.size} stale contexts and ${this.#staleResources.size} stale resources remain until their programs end`);
    this.#flushQueue();
  }
  /** No new renderer: what queued is answered as while lost (the new context too: stale). */
  #renewFailed(e) {
    this.#renewFailedAt = performance.now();
    const why2 = e?.message ?? String(e);
    this.stats.lastError = `the WebGL2 context was lost, and no new renderer could be made: ${why2}`;
    this.#log(`[gl] virtio-gpu: no new renderer after the loss: ${why2}; the next GL program tries again`);
    this.#flushQueue();
  }
  #flushQueue() {
    const q = this.#queue ?? [];
    this.#queue = null;
    for (const { req, done } of q) {
      const r = this.#run(req);
      done?.(r);
    }
  }
  #done(seq) {
    if (this.#lost) return true;
    return (this.#core.gpu.fencesDone() - seq | 0) >= 0 || (this.#floor - seq | 0) >= 0;
  }
  /** Polls from later tasks (WebGL fences signal between tasks): messages first, then 1 ms timeouts. */
  #later() {
    if (this.#rounds++ < 16) {
      if (!this.#wake) {
        const ch = new MessageChannel();
        ch.port1.onmessage = () => this.#poll();
        this.#wake = ch.port2;
      }
      this.#wake.postMessage(0);
    } else setTimeout(() => this.#poll(), 1);
  }
  #poll() {
    while (this.#waits.length && this.#done(this.#waits[0].need)) {
      const w = this.#waits.shift();
      this.stats.parkedMs += performance.now() - w.since;
      w.resolve();
    }
    this.#polling = this.#waits.length > 0;
    if (this.#polling) this.#later();
  }
  #setScanout(s) {
    const was = this.#scanout;
    if (!s) {
      if (!was) return;
      this.#scanout = null;
      this.#bitmap?.close();
      this.#bitmap = null;
      this.#drawn = -1;
    } else {
      if (was && was.resource === s.resource && was.x === s.x && was.y === s.y && was.width === s.width && was.height === s.height) return;
      this.#scanout = { ...s, seq: was?.seq ?? 0 };
    }
    try {
      this.onFrame?.();
    } catch {
    }
  }
  /**
   * Blit the scanout into the drawing buffer, opaque (kw_vgpu_present: the
   * drawing buffer has alpha for image()), and take it as an ImageBitmap.
   */
  #present() {
    const s = this.#scanout, c = this.#core;
    if (this.#lost) return;
    const canvas = c.gl.canvas;
    if (canvas.width !== s.width || canvas.height !== s.height) {
      canvas.width = s.width;
      canvas.height = s.height;
    }
    if (c.gpu.present(s.resource, s.x, s.y, s.width, s.height) < 0) {
      this.#log(`[gl] virtio-gpu: cannot present resource ${s.resource}`);
      return;
    }
    this.#hold = c.gpu.fence();
    this.#bitmap?.close();
    this.#bitmap = typeof canvas.transferToImageBitmap === "function" ? canvas.transferToImageBitmap() : null;
    s.seq++;
    this.stats.presents++;
    try {
      this.onFrame?.();
    } catch {
    }
  }
};
export {
  GpuRenderer,
  VA_PORT,
  VaHost
};
