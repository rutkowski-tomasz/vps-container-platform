const enc = new TextEncoder();
const skip = /(^|\/)(node_modules|\.git|\.next|\.venv|__pycache__|\.DS_Store)(\/|$)/;

/** Packs a folder picked in the browser the way `adj up` does, without a server or a library. */
export async function pack(files: { path: string; file: File }[]): Promise<{ blob: Blob; count: number }> {
  const parts: BlobPart[] = []; let count = 0;
  const field = (b: Uint8Array, at: number, s: string) => b.set(enc.encode(s), at);
  const header = (name: string, size: number, type: string) => {
    const h = new Uint8Array(512); field(h, 0, name); field(h, 100, "0000644\0"); field(h, 108, "0000000\0"); field(h, 116, "0000000\0"); field(h, 124, size.toString(8).padStart(11, "0") + "\0"); field(h, 136, "00000000000\0"); field(h, 148, "        "); field(h, 156, type); field(h, 257, "ustar\x0000");
    field(h, 148, h.reduce((a, b) => a + b, 0).toString(8).padStart(6, "0") + "\0 "); return h;
  };
  const pad = (n: number) => new Uint8Array((512 - (n % 512)) % 512);
  for (const { path, file } of files) {
    if (skip.test(path)) continue;
    const name = enc.encode(path);
    // Paths over 100 bytes go in a PAX record, whose own length is part of the record.
    if (name.length > 100) { const body = ` path=${path}\n`; let n = enc.encode(body).length + 1; while (`${n}`.length + enc.encode(body).length !== n) n = `${n}`.length + enc.encode(body).length; const rec = enc.encode(n + body); parts.push(header("pax", rec.length, "x"), rec, pad(rec.length)); }
    parts.push(header(name.length > 100 ? "long" : path, file.size, "0"), file, pad(file.size)); count++;
  }
  parts.push(new Uint8Array(1024));
  return { blob: await new Response(new Blob(parts).stream().pipeThrough(new CompressionStream("gzip"))).blob(), count };
}

export async function dropped(items: DataTransferItemList): Promise<{ path: string; file: File }[]> {
  const out: { path: string; file: File }[] = [], roots = [...items].map((i) => i.webkitGetAsEntry()).filter((e): e is FileSystemEntry => !!e);
  const walk = async (e: FileSystemEntry, base: string): Promise<void> => {
    if (skip.test(base + e.name)) return;
    if (e.isFile) { out.push({ path: base + e.name, file: await new Promise((ok, no) => (e as FileSystemFileEntry).file(ok, no)) }); return; }
    const r = (e as FileSystemDirectoryEntry).createReader();
    for (;;) { const some = await new Promise<FileSystemEntry[]>((ok, no) => r.readEntries(ok, no)); if (!some.length) break; for (const c of some) await walk(c, `${base}${e.name}/`); }
  };
  for (const e of roots) await walk(e, "");
  return roots.length === 1 && roots[0].isDirectory ? out.map((f) => ({ ...f, path: f.path.slice(roots[0].name.length + 1) })) : out;
}
