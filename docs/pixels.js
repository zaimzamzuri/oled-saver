function glow(canvas, { draw, back = null, most = 380000, still = false, soft = 1, drag = null, passes = 4 }) {
const cv = canvas.getContext('2d', { willReadFrequently: true }), N = 4; let W = 0, H = 0, D = 1, w4 = 0, h4 = 0, F, A, B2, r0, r1, im, px, lut = null, on = false, last = 0, took = 0, count = 0, t0 = performance.now();
const table = () => { lut = back && [0, 1, 2].map((c) => Uint8ClampedArray.from({ length: 2048 }, (_, i) => back[c] + (255 - back[c]) * (1 - Math.exp(-i / 2048 * 5)))); }; table();
const cover = new Float32Array(2048).map((_, i) => 1 - Math.exp(-i / 2048 * 6));
const resize = () => {
const r = canvas.getBoundingClientRect(); if (r.width < 4 || r.height < 4) return false; D = Math.min(devicePixelRatio || 1, Math.sqrt(most / (r.width * r.height)), 2); W = Math.max(8, Math.round(r.width * D) & ~3); H = Math.max(8, Math.round(r.height * D) & ~3); if (canvas.width === W && canvas.height === H && F) return true;
canvas.width = W; canvas.height = H; w4 = W >> 2; h4 = H >> 2; F = new Float32Array(W * H * N); A = new Float32Array(w4 * h4 * N); B2 = new Float32Array(w4 * h4 * N); r0 = new Float32Array(W * N); r1 = new Float32Array(W * N); im = cv.createImageData(W, H); px = im.data; return true;
};
const g = {
get F() { return F; }, get W() { return W; }, get H() { return H; }, get D() { return D; }, w: 0, h: 0, pointer: null, still, spin: 0, yaw: 0, pitch: 0, held: false,
dot(x, y, c, v) { const xi = x | 0, yi = y | 0; if (x < 0 || y < 0 || xi > W - 2 || yi > H - 2) return; const fx = x - xi, fy = y - yi, R = c[0] * v, G = c[1] * v, L = c[2] * v; let q = (yi * W + xi) * N, w = (1 - fx) * (1 - fy); F[q] += R * w; F[q + 1] += G * w; F[q + 2] += L * w; F[q + 3] += v * w; q += N; w = fx * (1 - fy); F[q] += R * w; F[q + 1] += G * w; F[q + 2] += L * w; F[q + 3] += v * w; q += (W - 1) * N; w = (1 - fx) * fy; F[q] += R * w; F[q + 1] += G * w; F[q + 2] += L * w; F[q + 3] += v * w; q += N; w = fx * fy; F[q] += R * w; F[q + 1] += G * w; F[q + 2] += L * w; F[q + 3] += v * w; },
halo(x, y, c, v) { if (x < 0 || y < 0 || x >= w4 * 4 || y >= h4 * 4) return; const q = ((y >> 2) * w4 + (x >> 2)) * N; A[q] += c[0] * v; A[q + 1] += c[1] * v; A[q + 2] += c[2] * v; A[q + 3] += v; },
ball(x, y, rad, c, v = 1, h = 1) { const R = Math.ceil(rad * D * 2), s = 1 / (rad * D * rad * D * .5); if (x < -R || y < -R || x > W + R || y > H + R) return; const x0 = Math.round(x), y0 = Math.round(y), dx = x0 - x, dy = y0 - y; for (let j = -R; j <= R; j++) { const Y = y0 + j; if (Y < 0 || Y >= H) continue; for (let i = -R; i <= R; i++) { const X = x0 + i; if (X < 0 || X >= W) continue; const e = Math.exp(-((i + dx) ** 2 + (j + dy) ** 2) * s) * v; if (e < .008) continue; const q = (Y * W + X) * N; F[q] += c[0] * e; F[q + 1] += c[1] * e; F[q + 2] += c[2] * e; F[q + 3] += e; } } if (h) { const k = v * h * rad * rad * .055 * soft; for (const [i, j] of [[0, 0], [4, 0], [-4, 0], [0, 4], [0, -4], [6, 6], [-6, 6], [6, -6], [-6, -6]]) g.halo(x + i, y + j, c, k); } },
disc(x, y, rad, c, v = 3) { const R = rad * D, a = Math.max(0, Math.ceil(x - R - 1)), b = Math.min(W - 1, x + R + 1), y1 = Math.min(H - 1, y + R + 1); for (let Y = Math.max(0, Math.ceil(y - R - 1)); Y <= y1; Y++) for (let X = a; X <= b; X++) { const d = R - Math.hypot(X - x, Y - y) + .5; if (d <= 0) continue; const e = v * Math.min(1, d), q = (Y * W + X) * N; F[q] += c[0] * e; F[q + 1] += c[1] * e; F[q + 2] += c[2] * e; F[q + 3] += e; } },
line(x0, y0, x1, y1, c, v, wide = 1) { const l = Math.hypot(x1 - x0, y1 - y0); if (!(l < 6000)) return; const m = Math.max(1, l / 1.1 | 0), nx = -(y1 - y0) / (l || 1), ny = (x1 - x0) / (l || 1), k = Math.max(1, Math.round(wide * D)); for (let q = 0; q < k; q++) { const o = (q - (k - 1) / 2) * .8; for (let i = 0; i < m; i++) { const t = i / m; g.dot(x0 + (x1 - x0) * t + nx * o, y0 + (y1 - y0) * t + ny * o, c, v); } } },
tile(x, y, n, c, v) { const x1 = Math.min(W, x + n), y1 = Math.min(H, y + n); x = Math.max(0, x); y = Math.max(0, y); for (let Y = y | 0; Y < y1; Y++) { const a = (Math.min(Y + 1, y1) - Math.max(Y, y)) * v; let q = (Y * W + (x | 0)) * N; for (let X = x | 0; X < x1; X++, q += N) { const e = (Math.min(X + 1, x1) - Math.max(X, x)) * a; F[q] += c[0] * e; F[q + 1] += c[1] * e; F[q + 2] += c[2] * e; F[q + 3] += e; } } },
hide(x, y, rad, keep = 0) { const R = rad * D, a = Math.max(0, Math.ceil(x - R)), b = Math.min(W - 1, x + R), y1 = Math.min(H - 1, y + R); for (let Y = Math.max(0, Math.ceil(y - R)); Y <= y1; Y++) { const s = Math.sqrt(Math.max(0, R * R - (Y - y) ** 2)), from = Math.max(a, Math.ceil(x - s)), to = Math.min(b, x + s); for (let X = from; X <= to; X++) { const q = (Y * W + X) * N; F[q] *= keep; F[q + 1] *= keep; F[q + 2] *= keep; F[q + 3] *= keep; } } },
};
const frame = (now) => {
const r = canvas.getBoundingClientRect(); g.w = r.width; g.h = r.height; F.fill(0); A.fill(0); if (!g.held) { g.spin *= .94; g.yaw += g.spin; }
draw(g, (now - t0) / 1000);
for (let k = 0; k < passes; k++) { const s = k & 1 ? w4 * N : N, a = k & 1 ? B2 : A, to = k & 1 ? A : B2, row = w4 * N, end = a.length;
for (let i = 0; i < end; i++) { const c = k & 1 ? i : i % row, far = k & 1 ? end : row, e = i - s, f = i + s; to[i] = c >= s * 2 && c < far - s * 2 ? (a[e - s] + a[e] + a[i] + a[f] + a[f + s]) * .2 : ((c >= s * 2 ? a[e - s] : 0) + (c >= s ? a[e] : 0) + a[i] + (c < far - s ? a[f] : 0) + (c < far - s * 2 ? a[f + s] : 0)) * .2; } }
const stretch = (y4, R) => { y4 = Math.max(0, Math.min(h4 - 1, y4)); for (let x = 0; x < W; x++) { const u = Math.max(0, (x - 1.5) / 4), i = Math.min(w4 - 2, u | 0), t = u - i, q = (y4 * w4 + i) * N, o = x * N; R[o] = A[q] + (A[q + 4] - A[q]) * t; R[o + 1] = A[q + 1] + (A[q + 5] - A[q + 1]) * t; R[o + 2] = A[q + 2] + (A[q + 6] - A[q + 2]) * t; R[o + 3] = A[q + 3] + (A[q + 7] - A[q + 3]) * t; } };
let up = -9; for (let y = 0; y < H; y++) { const u = (y - 1.5) / 4, i = Math.floor(u), t = u - i; if (i !== up) { if (i === up + 1) { const x = r0; r0 = r1; r1 = x; } else stretch(i, r0); stretch(i + 1, r1); up = i; }
let q = y * W * 4, o = q; const end = W * 4;
if (lut) for (let x = 0; x < end; x += 4, q += 4, o += 4) { const a = (F[o] + r0[x] + (r1[x] - r0[x]) * t) * 512 | 0, b = (F[o + 1] + r0[x + 1] + (r1[x + 1] - r0[x + 1]) * t) * 512 | 0, c = (F[o + 2] + r0[x + 2] + (r1[x + 2] - r0[x + 2]) * t) * 512 | 0; px[q] = lut[0][a > 2047 ? 2047 : a]; px[q + 1] = lut[1][b > 2047 ? 2047 : b]; px[q + 2] = lut[2][c > 2047 ? 2047 : c]; px[q + 3] = 255; }
else for (let x = 0; x < end; x += 4, q += 4, o += 4) { const s = F[o + 3] + r0[x + 3] + (r1[x + 3] - r0[x + 3]) * t; if (s < .004) { px[q + 3] = 0; continue; } const k = 255 / s, m = s * 341 | 0; px[q] = (F[o] + r0[x] + (r1[x] - r0[x]) * t) * k; px[q + 1] = (F[o + 1] + r0[x + 1] + (r1[x + 1] - r0[x + 1]) * t) * k; px[q + 2] = (F[o + 2] + r0[x + 2] + (r1[x + 2] - r0[x + 2]) * t) * k; px[q + 3] = cover[m > 2047 ? 2047 : m] * 255; } }
cv.putImageData(im, 0, 0);
};
const loop = (now) => { if (!on) return; if (now - last > 30 && F) { const t = performance.now(); last = now; frame(t); took = took * .95 + (performance.now() - t) * .05; if (!(++count % 30)) canvas.dataset.ms = took.toFixed(1); if (took > 24 && most > 120000) { most *= .7; took = 12; F = null; resize(); } } requestAnimationFrame(loop); };
const once = () => { if (resize() && (still || !on)) frame(still ? t0 + 1e6 : performance.now()); };
new ResizeObserver(once).observe(canvas); once();
new IntersectionObserver(([e]) => { g.seen = e.isIntersecting; if (g.seen && !on && !still) { on = true; requestAnimationFrame(loop); } else if (!g.seen) on = false; }).observe(canvas);
let grip = null; canvas.addEventListener('pointermove', (e) => { const r = canvas.getBoundingClientRect(); g.pointer = [(e.clientX - r.left) / r.width * W, (e.clientY - r.top) / r.height * H]; if (!grip) return; const a = g.yaw; g.yaw = grip[2] + (e.clientX - grip[0]) / r.width * 3.4; g.spin = (g.yaw - a) * .7; if (e.pointerType === 'mouse') g.pitch = Math.max(-1, Math.min(1, grip[3] + (e.clientY - grip[1]) / r.height * 2)); if (still) once(); });
canvas.addEventListener('pointerleave', () => { g.pointer = null; });
if (drag) { canvas.style.touchAction = 'pan-y'; canvas.style.cursor = 'grab'; canvas.addEventListener('pointerdown', (e) => { grip = [e.clientX, e.clientY, g.yaw, g.pitch]; g.held = true; canvas.setPointerCapture(e.pointerId); canvas.style.cursor = 'grabbing'; drag(); }); for (const k of ['pointerup', 'pointercancel', 'lostpointercapture']) canvas.addEventListener(k, () => { grip = null; g.held = false; canvas.style.cursor = 'grab'; }); }
g.once = once; g.paper = (c) => { back = c; table(); once(); }; return g;
}
export function desk(canvas, { tags, onstate = () => {} }) {
const still = matchMedia('(prefers-reduced-motion: reduce)').matches, WHITE = [.82, .88, 1], GREY = [.34, .4, .52], BLUE = [.2, .46, 1], WARM = [1, .62, .22], MOON = [.42, .76, 1], FOOT = [.3, .34, .44];
const inside = (x, y, [a, b, w, h]) => x > a && x < a + w && y > b && y < b + h, mix = (a, b, t) => a.map((v, i) => v + (b[i] - v) * t);
const SCREENS = [
{ x: -.93, z: .20, turn: .52, w: .40, h: .68, at: (x, y) => (inside(x, y, [.08, .05, .84, .4]) || inside(x, y, [.08, .53, .84, .4]) ? (y % .48 < .105 ? GREY : WHITE) : [.1, .13, .2]) },
{ x: 0, z: -.06, turn: 0, w: 1.08, h: .62, oled: true, at: (x, y) => (inside(x, y, [.06, .1, .52, .66]) ? (y < .18 ? GREY : inside(x, y, [.1, .26, .3, .05]) || inside(x, y, [.1, .38, .4, .03]) || inside(x, y, [.1, .46, .36, .03]) || inside(x, y, [.1, .54, .4, .03]) ? BLUE : WHITE) : inside(x, y, [.64, .14, .28, .1]) || inside(x, y, [.64, .3, .2, .1]) ? WHITE : y > .93 ? GREY : mix(BLUE, WARM, Math.max(0, Math.min(1, (x + y) * .75 - .35))).map((v) => v * .62)) },
{ x: .98, z: .20, turn: -.52, w: .86, h: .38, at: (x, y) => (inside(x, y, [.04, .1, .44, .78]) || inside(x, y, [.52, .1, .44, .78]) ? (y < .2 ? GREY : WHITE) : [.1, .13, .2]) }];
for (const s of SCREENS) { const n = Math.round(s.w / .0148), m = Math.round(s.h / .0148); s.px = []; for (let j = 0; j < m; j++) for (let i = 0; i < n; i++) { const u = (i + .5) / n, v = (j + .5) / m; s.px.push([(u - .5) * s.w, .11 + (1 - v) * s.h, s.at(u, v), u, v]); } s.c = Math.cos(s.turn); s.s = Math.sin(s.turn); }
let off = 0, want = 0, last = 0, since = 0, wait = 3.2;
const draw = (g, t) => {
const dt = Math.min(.1, t - last); last = t; since += dt; if (still) { off = want; } else if (want === 0 && since > wait) { want = 1; since = 0; onstate(true); } else if (want === 1 && since > 6.5) { want = 0; since = 0; wait = 3.6; onstate(false); } off += (want - off) * Math.min(1, dt * (want ? 1.5 : 7));
if (!g.held && !still) { g.yaw *= .985; g.pitch *= .985; }
const slim = g.W / g.D < 600, S = slim ? g.W * .385 : Math.min(g.W * .32, g.H * .86), cx = g.W * (slim ? .47 : .478), cy = g.H * .74, yaw = Math.max(-1.1, Math.min(1.1, g.yaw * .8)) + (still ? -.12 : Math.sin(t * .3) * .13), tilt = Math.max(.02, Math.min(.7, .15 + g.pitch * .4)), sy = Math.sin(yaw), cw = Math.cos(yaw), sp = Math.sin(tilt), cp = Math.cos(tilt), cam = 3.4;
const see = (x, y, z) => { const a = x * cw + z * sy, b = z * cw - x * sy, u = y * cp - b * sp, d = y * sp + b * cp, k = cam / (cam - d); return [cx + a * S * k, cy - u * S * k, k, d]; }, put = (s, x, y) => see(s.x + x * s.c, y, s.z - x * s.s);
const order = SCREENS.map((s, i) => [see(s.x, 0, s.z)[3], s, i]).sort((a, b) => a[0] - b[0]);
for (const [, s, i] of order) {
for (const [x, y, c, u, v] of s.px) {
let l = 1; if (s.oled) { const wave = off * 1.7 - Math.hypot(u - .5, (v - .5) * .6) * 1.15; l = 1 - Math.max(0, Math.min(1, wave * 3)); if (l < .004) continue; }
const p = put(s, x, y), n = S * .0148 * p[2] * .76; g.tile(p[0] - n / 2, p[1] - n / 2, n, c, l * 1.5); g.halo(p[0], p[1], c, l * .3);
const q = put(s, x, -y * .94), f = l * .3 * Math.max(0, 1 - y / .75) ** 1.5; if (f > .01) { g.tile(q[0] - n / 2, q[1] - n / 2, n, c, f); g.halo(q[0], q[1], c, f * .3); }
}
const W = s.w / 2 + .014, a = .096, b = .124 + s.h, R = [[-W, a], [W, a], [W, b], [-W, b]], c = s.oled ? MOON : [.36, .4, .5], v = s.oled ? .5 + off * .5 : .5; for (let k = 0; k < 4; k++) { const p = put(s, ...R[k]), q = put(s, ...R[(k + 1) % 4]); g.line(p[0], p[1], q[0], q[1], c, v, 1.6); }
const f = put(s, 0, a), h = put(s, 0, .015); g.line(f[0], f[1], h[0], h[1], FOOT, .55, 4); let o = null; for (let k = 0; k <= 30; k++) { const p = see(s.x + Math.cos(k / 30 * 6.2832) * .13, .01, s.z + Math.sin(k / 30 * 6.2832) * .07); if (o) g.line(o[0], o[1], p[0], p[1], FOOT, .5, 1.4); o = p; }
const e = tags[i], m = put(s, 0, -.03); if (e) e.style.transform = `translate(${(m[0] / g.D).toFixed(1)}px,${(m[1] / g.D + 14).toFixed(1)}px) translate(-50%,0)`;
if (s.oled && off > .55) { const k = (off - .55) / .45, mx = still ? 0 : Math.sin(t * .37) * .34, my = .42 + (still ? 0 : Math.cos(t * .29) * .15), p = put(s, mx, my), r = .052 * S; for (let y = -r; y <= r; y += .8) for (let x = -r; x <= r; x += .8) if (x * x + y * y < r * r && (x - r * .52) ** 2 + (y + r * .36) ** 2 > r * r * .82) g.dot(p[0] + x, p[1] + y, MOON, 1.1 * k); g.halo(p[0], p[1], MOON, 8 * k); }
}
};
if (still) want = 1; const g = glow(canvas, { draw, back: [0, 0, 0], still, most: 480000, drag: () => canvas.dispatchEvent(new Event('grab')) });
return Object.assign(g, { toggle() { want = want ? 0 : 1; since = -5; onstate(!!want); if (still) g.once(); return !!want; } });
}
export function pixels(canvas, { onswap = () => {} } = {}) {
const still = matchMedia('(prefers-reduced-motion: reduce)').matches, NX = 15, NZ = 11, RGB = [[1, .1, .12], [.12, 1, .25], [.16, .3, 1]], ink = (i, j) => (j === 3 && i > 2 && i < 12) || (j === 5 && i > 2 && i < 10) || (j === 7 && i > 2 && i < 11); let side = -1;
const draw = (g, t) => {
const lap = still ? .9 : t / 3.4, k = Math.floor(lap) % 2, e = Math.min(1, lap % 1 * 4.5), ease = e * e * (3 - 2 * e); if (k !== side) { side = k; onswap(k); }
const S = g.W * .062, cx = g.W / 2, cy = g.H * .53, yaw = g.yaw + .62 + (still ? 0 : Math.sin(t * .21) * .16), tilt = Math.max(.25, Math.min(1.35, .72 + g.pitch * .6)), sy = Math.sin(yaw), cw = Math.cos(yaw), sp = Math.sin(tilt), cp = Math.cos(tilt), cam = 22, see = (x, y, z) => { const a = x * cw + z * sy, b = z * cw - x * sy, u = y * cp - b * sp, d = y * sp + b * cp, q = cam / (cam - d); return [cx + a * S * q, cy - u * S * q, q, d]; };
for (let j = 0; j < NZ; j++) for (let i = 0; i < NX; i++) { const x = i - (NX - 1) / 2, z = j - (NZ - 1) / 2, on = (i + j) % 2 === k ? ease : 1 - ease, h = on * 1.15, base = [[-.42, -.42], [.42, -.42], [.42, .42], [-.42, .42]].map(([a, b]) => see(x + a, 0, z + b)); for (let q = 0; q < 4; q++) g.line(base[q][0], base[q][1], base[(q + 1) % 4][0], base[(q + 1) % 4][1], [.3, .36, .5], .22);
if (on > .02) for (let s = 0; s < 3; s++) { const X = x + (s - 1) * .27, c = RGB[s], v = on * (ink(i, j) ? .16 : 1); for (let q = -3; q <= 3; q++) { const p = see(X, h, z + q * .115); g.ball(p[0], p[1], S * .085 * p[2] / g.D, c, v * 1.35, .55); } const a = see(X, 0, z), b = see(X, h, z); g.line(a[0], a[1], b[0], b[1], c, v * .22, 1); } }
};
return glow(canvas, { draw, back: [0, 0, 0], still, most: 360000, drag: () => canvas.dispatchEvent(new Event('grab')) });
}

