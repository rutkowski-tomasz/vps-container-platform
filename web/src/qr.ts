// A QR code for one short text (byte mode, error correction M, versions 1 to 10), as an SVG path of unit squares.
const ECC = [10, 16, 26, 18, 24, 16, 18, 22, 22, 26], BLOCKS = [1, 1, 1, 2, 2, 4, 4, 4, 5, 5];

const mul = (x: number, y: number) => { let z = 0; for (let i = 7; i >= 0; i--) { z = (z << 1) ^ ((z >>> 7) * 0x11d); z ^= ((y >>> i) & 1) * x; } return z; };
function remainder(data: number[], degree: number) {
  const div: number[] = Array(degree).fill(0); div[degree - 1] = 1; let root = 1;
  for (let i = 0; i < degree; i++) { for (let j = 0; j < degree; j++) { div[j] = mul(div[j], root); if (j + 1 < degree) div[j] ^= div[j + 1]; } root = mul(root, 2); }
  const r: number[] = Array(degree).fill(0);
  for (const b of data) { const f = b ^ r.shift()!; r.push(0); div.forEach((d, i) => (r[i] ^= mul(d, f))); }
  return r;
}

function codewords(bytes: Uint8Array): { version: number; words: number[] } {
  const raw = (v: number) => { let n = (16 * v + 128) * v + 64; if (v >= 2) { const a = Math.floor(v / 7) + 2; n -= (25 * a - 10) * a - 55; if (v >= 7) n -= 36; } return n >> 3; };
  let version = 1; const room = (v: number) => raw(v) - ECC[v - 1] * BLOCKS[v - 1], head = (v: number) => (v < 10 ? 12 : 20);
  while (version <= 10 && bytes.length * 8 + head(version) > room(version) * 8) version++;
  if (version > 10) throw new Error("too long for a small QR code");
  const bits: number[] = [], put = (v: number, n: number) => { for (let i = n - 1; i >= 0; i--) bits.push((v >>> i) & 1); };
  put(4, 4); put(bytes.length, version < 10 ? 8 : 16); bytes.forEach((b) => put(b, 8));
  put(0, Math.min(4, room(version) * 8 - bits.length)); while (bits.length % 8) bits.push(0);
  const data: number[] = []; for (let i = 0; i < bits.length; i += 8) data.push(bits.slice(i, i + 8).reduce((a, b) => a * 2 + b, 0));
  for (let p = 0xec; data.length < room(version); p ^= 0xec ^ 0x11) data.push(p);
  const n = BLOCKS[version - 1], ecc = ECC[version - 1], total = raw(version), short = n - (total % n), len = Math.floor(total / n) - ecc, blocks: { d: number[]; e: number[] }[] = [];
  for (let i = 0, k = 0; i < n; i++) { const d = data.slice(k, (k += len + (i < short ? 0 : 1))); blocks.push({ d, e: remainder(d, ecc) }); }
  const words: number[] = []; for (let i = 0; i <= len; i++) for (const b of blocks) if (i < b.d.length) words.push(b.d[i]); for (let i = 0; i < ecc; i++) for (const b of blocks) words.push(b.e[i]);
  return { version, words };
}

export function qr(text: string): { size: number; path: string } {
  const { version, words } = codewords(new TextEncoder().encode(text)), size = version * 4 + 17;
  const on = Array.from({ length: size }, () => Array<boolean>(size).fill(false)), fixed = on.map((r) => r.slice());
  const set = (x: number, y: number, v: boolean) => { if (x >= 0 && y >= 0 && x < size && y < size) { on[y][x] = v; fixed[y][x] = true; } };
  for (let i = 0; i < size; i++) { set(6, i, i % 2 === 0); set(i, 6, i % 2 === 0); }
  for (const [cx, cy] of [[3, 3], [size - 4, 3], [3, size - 4]]) for (let y = -4; y <= 4; y++) for (let x = -4; x <= 4; x++) { const d = Math.max(Math.abs(x), Math.abs(y)); set(cx + x, cy + y, d !== 2 && d !== 4); }
  if (version > 1) {
    const count = Math.floor(version / 7) + 2, step = Math.floor((version * 8 + count * 3 + 5) / (count * 4 - 4)) * 2, at = [6]; for (let p = size - 7; at.length < count; p -= step) at.splice(1, 0, p);
    at.forEach((cx, i) => at.forEach((cy, j) => { if (!((i === 0 && j === 0) || (i === 0 && j === count - 1) || (i === count - 1 && j === 0))) for (let y = -2; y <= 2; y++) for (let x = -2; x <= 2; x++) set(cx + x, cy + y, Math.max(Math.abs(x), Math.abs(y)) !== 1); }));
  }
  if (version >= 7) { let r = version; for (let i = 0; i < 12; i++) r = (r << 1) ^ ((r >>> 11) * 0x1f25); const b = (version << 12) | r; for (let i = 0; i < 18; i++) { const v = ((b >>> i) & 1) === 1, x = size - 11 + (i % 3), y = Math.floor(i / 3); set(x, y, v); set(y, x, v); } }
  const format = (mask: number) => {
    let r = mask; for (let i = 0; i < 10; i++) r = (r << 1) ^ ((r >>> 9) * 0x537); const b = ((mask << 10) | r) ^ 0x5412, bit = (i: number) => ((b >>> i) & 1) === 1;
    for (let i = 0; i <= 5; i++) set(8, i, bit(i)); set(8, 7, bit(6)); set(8, 8, bit(7)); set(7, 8, bit(8)); for (let i = 9; i < 15; i++) set(14 - i, 8, bit(i));
    for (let i = 0; i < 8; i++) set(size - 1 - i, 8, bit(i)); for (let i = 8; i < 15; i++) set(8, size - 15 + i, bit(i)); set(8, size - 8, true);
  };
  format(0);
  let i = 0;
  for (let right = size - 1; right >= 1; right -= 2) { if (right === 6) right = 5; for (let v = 0; v < size; v++) for (let j = 0; j < 2; j++) { const x = right - j, y = ((right + 1) & 2) === 0 ? size - 1 - v : v; if (!fixed[y][x] && i < words.length * 8) { on[y][x] = ((words[i >>> 3] >>> (7 - (i & 7))) & 1) === 1; i++; } } }
  // Any mask can be read. The one with the fewest runs and blocks of one colour is the easiest for a camera.
  const masks = [(x: number, y: number) => (x + y) % 2, (_: number, y: number) => y % 2, (x: number) => x % 3, (x: number, y: number) => (x + y) % 3, (x: number, y: number) => (Math.floor(x / 3) + Math.floor(y / 2)) % 2, (x: number, y: number) => ((x * y) % 2) + ((x * y) % 3), (x: number, y: number) => (((x * y) % 2) + ((x * y) % 3)) % 2, (x: number, y: number) => (((x + y) % 2) + ((x * y) % 3)) % 2];
  const apply = (m: number) => { for (let y = 0; y < size; y++) for (let x = 0; x < size; x++) if (!fixed[y][x] && masks[m](x, y) === 0) on[y][x] = !on[y][x]; };
  const cost = () => { let c = 0; for (let y = 0; y < size; y++) for (let x = 0; x < size; x++) { const v = on[y][x]; if (x > 3 && [1, 2, 3, 4].every((k) => on[y][x - k] === v)) c++; if (y > 3 && [1, 2, 3, 4].every((k) => on[y - k][x] === v)) c++; if (x && y && on[y][x - 1] === v && on[y - 1][x] === v && on[y - 1][x - 1] === v) c += 3; } return c; };
  let best = 0, least = Infinity; for (let m = 0; m < 8; m++) { apply(m); format(m); const c = cost(); if (c < least) [best, least] = [m, c]; apply(m); }
  apply(best); format(best);
  return { size, path: on.map((r, y) => r.map((v, x) => (v ? `M${x} ${y}h1v1h-1z` : "")).join("")).join("") };
}
