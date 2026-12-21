import fs from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { spawnSync } from "node:child_process";
import sharp from "sharp";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
const assets = path.join(root, "assets/latia");
const inventory = JSON.parse(await fs.readFile(path.join(assets, "original-inventory.json"), "utf8"));
const output = [];
const temporary = path.join(root, ".artifacts/latia-asset-build");
await fs.mkdir(temporary, { recursive: true });
const frameCache = new Map();
const sourceFile = name => path.join(assets, `${name}.png`);

async function cell(name, columns, rows, index) {
  const key = `${name}:${index}`;
  if (frameCache.has(key)) return frameCache.get(key);
  const metadata = await sharp(sourceFile(name)).metadata();
  const left = Math.round((index % columns) * metadata.width / columns);
  const top = Math.round(Math.floor(index / columns) * metadata.height / rows);
  const right = Math.round((index % columns + 1) * metadata.width / columns);
  const bottom = Math.round((Math.floor(index / columns) + 1) * metadata.height / rows);
  const buffer = await sharp(sourceFile(name)).extract({ left, top, width: right - left, height: bottom - top }).png().toBuffer();
  frameCache.set(key, buffer);
  return buffer;
}

const moods = ["元气", "原生", "学习", "害羞", "工作中", "已中断", "已处理", "平静", "开心", "思考中", "思考强度", "感动", "担心", "提醒", "撒娇", "治愈", "温柔", "激动", "知性", "离线", "聆听中", "自定义", "连接中", "陪伴中", "难过"];
const stickerMap = {
  hi: ["a", 0], airkiss: ["a", 1], awesome: ["a", 2], awkward: ["a", 3], calm: ["a", 4], blushhard: ["a", 5],
  "clingy-confused": ["a", 6], confident: ["a", 7], copythat: ["a", 8], deadtired: ["a", 9], dreak: ["a", 10], eating: ["a", 11],
  fighting: ["a", 12], hurtcry: ["a", 13], hugtight: ["a", 14], hmph: ["a", 15], hello: ["a", 18], hellyeah: ["a", 17],
  goodnight: ["a", 19], goodmoring1: ["a", 20], giveup: ["a", 21], gigglelots: ["a", 22], free: ["a", 23], foryou: ["a", 24],
  ok: ["a", 25], missme: ["a", 26], midmeh: ["a", 27], madnow: ["a", 28], "love-happy": ["a", 29],
  "love-calm": ["b", 0], playful: ["b", 1], peek: ["b", 2], paninccrying: ["b", 3], outfast: ["b", 4], poorwallet: ["b", 5],
  please: ["b", 6], putmd: ["b", 7], shyshort: ["b", 8], sleepynow: ["b", 9], sobbinghard: ["b", 10], sogood: ["b", 11],
  sonice: ["b", 12], sotired: ["b", 13], teatime: ["b", 14], thanks: ["b", 15], thinking: ["b", 16], thumbsup: ["b", 17],
  vcayover: ["b", 18], weeploud: ["b", 19], whatswrong: ["b", 20], allset: ["b", 23], serious: ["a", 7],
};

async function render(input, width, height, format = "png") {
  let image = sharp(input).resize(width, height, { fit: "contain", background: { r: 0, g: 0, b: 0, alpha: 0 } });
  if (format === "jpeg") return image.flatten({ background: "#ffffff" }).jpeg({ quality: 94 }).toBuffer();
  return image.png().toBuffer();
}

async function animation(target, specification, sequence, name) {
  if (specification.format === "webp") {
    const chunk = (type, data) => {
      const header = Buffer.alloc(8); header.write(type, 0, "ascii"); header.writeUInt32LE(data.length, 4);
      return Buffer.concat([header, data, ...(data.length % 2 ? [Buffer.alloc(1)] : [])]);
    };
    const extended = Buffer.alloc(10); extended[0] = 0x12;
    extended.writeUIntLE(specification.width - 1, 4, 3); extended.writeUIntLE(specification.height - 1, 7, 3);
    const pieces = [chunk("VP8X", extended), chunk("ANIM", Buffer.alloc(6))];
    const cache = new Map();
    for (let index = 0; index < specification.pages; index++) {
      const frameIndex = Math.floor(index * sequence.length / specification.pages) % sequence.length;
      let bitmap = cache.get(frameIndex);
      if (!bitmap) {
        const encoded = await sharp(await render(sequence[frameIndex], specification.width, specification.height)).webp({ lossless: true }).toBuffer();
        const subchunks = [];
        for (let offset = 12; offset + 8 <= encoded.length;) {
          const size = encoded.readUInt32LE(offset + 4); const end = offset + 8 + size + size % 2;
          if (["VP8 ", "VP8L", "ALPH"].includes(encoded.toString("ascii", offset, offset + 4))) subchunks.push(encoded.subarray(offset, end));
          offset = end;
        }
        bitmap = Buffer.concat(subchunks); cache.set(frameIndex, bitmap);
      }
      const header = Buffer.alloc(16);
      header.writeUIntLE(specification.width - 1, 6, 3); header.writeUIntLE(specification.height - 1, 9, 3);
      header.writeUIntLE(specification.delay?.[index] ?? 125, 12, 3); header[15] = 2;
      pieces.push(chunk("ANMF", Buffer.concat([header, bitmap])));
    }
    const body = Buffer.concat(pieces); const riff = Buffer.alloc(12);
    riff.write("RIFF", 0); riff.writeUInt32LE(body.length + 4, 4); riff.write("WEBP", 8);
    await fs.writeFile(target, Buffer.concat([riff, body]));
    return;
  }
  const directory = path.join(temporary, name);
  await fs.mkdir(directory, { recursive: true });
  const count = specification.pages;
  for (let i = 0; i < count; i++) {
    const source = sequence[Math.floor(i * sequence.length / count) % sequence.length];
    await fs.writeFile(path.join(directory, `frame-${String(i).padStart(3, "0")}.png`), await render(source, specification.width, specification.height));
  }
  const args = ["-y", "-v", "error", "-framerate", "8", "-i", path.join(directory, "frame-%03d.png")];
  if (specification.format === "webp") args.push("-c:v", "libwebp_anim", "-lossless", "1", "-loop", "0", "-f", "webp");
  else args.push("-vf", "split[a][b];[a]palettegen=reserve_transparent=1[p];[b][p]paletteuse=alpha_threshold=96", "-loop", "0", "-f", "gif");
  args.push(target);
  const result = spawnSync(process.env.FFMPEG_PATH ?? "ffmpeg", args, { windowsHide: true, encoding: "utf8" });
  if (result.error || result.status !== 0) throw new Error(result.error?.message ?? result.stderr);
}

const thinking = await Promise.all(Array.from({ length: 8 }, (_, index) => cell("thinking-atlas", 4, 2, index)));
for (const item of inventory) {
  const relative = item.path;
  if (relative.includes("/models/") || relative === "src/renderer/settings/llatia.png") continue;
  const target = path.join(root, relative);
  await fs.mkdir(path.dirname(target), { recursive: true });
  const basename = path.basename(relative, path.extname(relative));
  let input = sourceFile("avatar-master");
  let origin = "avatar-master";
  if (relative.includes("/tast/")) { origin = "reference"; input = sourceFile("reference"); }
  const welcome = relative.match(/\/welcome\/(work|chat|code|learn)\.png$/);
  if (welcome) { origin = `welcome-${welcome[1]}`; input = sourceFile(origin); }
  else if (relative.includes("/stickers/")) {
    const mapping = stickerMap[basename.toLowerCase()];
    if (!mapping) throw new Error(`Missing sticker mapping: ${relative}`);
    origin = `stickers-${mapping[0]}:${mapping[1]}`;
    input = await cell(`stickers-${mapping[0]}`, 6, 5, mapping[1]);
  } else if (relative.includes("/status-moods/") || relative.includes("/status-float/")) {
    const index = moods.indexOf(basename);
    if (index < 0) throw new Error(`Missing mood mapping: ${relative}`);
    origin = `moods-atlas:${index}`; input = await cell("moods-atlas", 5, 5, index);
  } else if (relative.includes("/todo/")) {
    origin = `welcome-${basename.startsWith("code") ? "code" : basename.startsWith("learn") ? "learn" : "work"}`; input = sourceFile(origin);
  } else if (basename === "sidebar-bg" || relative.startsWith("build/installer/")) { origin = "background"; input = sourceFile(origin); }
  else if (basename === "思考组件") { origin = "moods-atlas:9"; input = await cell("moods-atlas", 5, 5, 9); }
  else if (relative.includes("/music/")) { origin = "moods-atlas:20"; input = await cell("moods-atlas", 5, 5, 20); }
  else if (relative.includes("/context-usage/")) {
    const index = { normal: 1, warm: 12, alert: 13, compact: 18 }[basename];
    origin = `moods-atlas:${index}`; input = await cell("moods-atlas", 5, 5, index);
  } else if (relative.includes("/latia-thinking-loop/")) {
    if (basename.startsWith("frame-")) { const index = Number(basename.slice(-2)) - 1; input = thinking[index]; origin = `thinking-atlas:${index}`; }
    else if (basename === "sprite-sheet") { input = sourceFile("thinking-atlas"); origin = "thinking-atlas"; }
  }
  if (item.pages > 1) {
    let frames = thinking;
    if (basename === "peek" || basename === "clingy-confused") {
      const kit = path.join(assets, "sticker-animation-atlas.png");
      try { await fs.access(kit); } catch { throw new Error("Missing sticker animation atlas."); }
      const offset = basename === "peek" ? 0 : 8;
      frames = await Promise.all(Array.from({ length: 8 }, (_, index) => cell("sticker-animation-atlas", 4, 4, index + offset)));
    }
    await animation(target, item, frames, basename);
  } else if (basename === "sidebar-bg") await sharp(input).resize(item.width, item.height, { fit: "cover" }).png().toFile(target);
  else await fs.writeFile(target, await render(input, item.width, item.height, item.format));
  const result = await sharp(target, { animated: true }).metadata();
  if (result.width !== item.width || (result.pageHeight ?? result.height) !== item.height || (result.pages ?? 1) !== item.pages)
    throw new Error(`Asset contract mismatch: ${relative}`);
  output.push({ path: relative, source: origin, width: item.width, height: item.height, frames: item.pages, format: result.format });
}

const petFrames = await Promise.all(Array.from({ length: 8 }, (_, index) => cell("pet-atlas", 4, 2, index)));
const petDirectory = path.join(root, "src/renderer/public/pet");
await fs.mkdir(petDirectory, { recursive: true });
for (let index = 0; index < petFrames.length; index++) {
  const normalized = await sharp(petFrames[index]).trim({ threshold: 12 }).resize(360, 470, { fit: "contain", background: { r: 0, g: 0, b: 0, alpha: 0 } }).extend({ top: 15, bottom: 15, left: 20, right: 20, background: { r: 0, g: 0, b: 0, alpha: 0 } }).png().toBuffer();
  await fs.writeFile(path.join(petDirectory, `latia-${index}.png`), normalized);
}
await fs.writeFile(path.join(petDirectory, "manifest.json"), JSON.stringify({ width: 400, height: 500, frames: 8, format: "rgba-png", source: "assets/latia/pet-atlas.png" }, null, 2));
output.push({ path: "src/renderer/public/pet/latia-*.png", source: "pet-atlas", width: 400, height: 500, frames: 8, format: "png" });
const installer = await sharp(sourceFile("background")).resize(164, 314, { fit: "cover" }).flatten({ background: "#ffffff" }).removeAlpha().raw().toBuffer();
const stride = Math.ceil(164 * 3 / 4) * 4;
const bitmap = Buffer.alloc(54 + stride * 314);
bitmap.write("BM"); bitmap.writeUInt32LE(bitmap.length, 2); bitmap.writeUInt32LE(54, 10);
bitmap.writeUInt32LE(40, 14); bitmap.writeInt32LE(164, 18); bitmap.writeInt32LE(314, 22);
bitmap.writeUInt16LE(1, 26); bitmap.writeUInt16LE(24, 28); bitmap.writeUInt32LE(stride * 314, 34);
for (let y = 0; y < 314; y++) for (let x = 0; x < 164; x++) {
  const from = (y * 164 + x) * 3, to = 54 + (313 - y) * stride + x * 3;
  bitmap[to] = installer[from + 2]; bitmap[to + 1] = installer[from + 1]; bitmap[to + 2] = installer[from];
}
await fs.writeFile(path.join(root, "build/installer/installer-sidebar.bmp"), bitmap);
await fs.copyFile(path.join(root, "assets/llatia.ico"), path.join(root, "assets/tray-icon.ico"));
output.push({ path: "build/installer/installer-sidebar.bmp", source: "background", width: 164, height: 314, frames: 1, format: "bmp" });
const silhouette = await sharp(sourceFile("avatar-master")).resize(96, 92, { fit: "contain" }).ensureAlpha().raw().toBuffer({ resolveWithObject: true });
for (let index = 0; index < silhouette.data.length; index += 4) { silhouette.data[index] = 255; silhouette.data[index + 1] = 255; silhouette.data[index + 2] = 255; }
await sharp(silhouette.data, { raw: silhouette.info }).png().toFile(path.join(root, "src/renderer/public/icons/latia-avatar-line-white.png"));
const avatarData = await sharp(sourceFile("avatar-master")).resize(96, 92, { fit: "contain" }).png().toBuffer();
await fs.writeFile(path.join(root, "src/renderer/public/icons/latia-avatar-line.svg"), `<svg xmlns="http://www.w3.org/2000/svg" width="96" height="92" viewBox="0 0 96 92"><image width="96" height="92" href="data:image/png;base64,${avatarData.toString("base64")}"/></svg>`);
await fs.writeFile(path.join(assets, "manifest.json"), JSON.stringify({ generator: "Built-in image_gen", identityReference: "reference.png", outputs: output }, null, 2));
console.log(`Built and verified ${output.length} LATIA character asset contracts.`);
