/** Normalize complete PCM16 WAV clips for compact IPC and a valid whole-reply replay cache. */
function pcmWave(pcm: Buffer, rate: number): Buffer {
  const wave = Buffer.alloc(44 + pcm.length);
  wave.write("RIFF", 0);
  wave.writeUInt32LE(36 + pcm.length, 4);
  wave.write("WAVEfmt ", 8);
  wave.writeUInt32LE(16, 16);
  wave.writeUInt16LE(1, 20);
  wave.writeUInt16LE(1, 22);
  wave.writeUInt32LE(rate, 24);
  wave.writeUInt32LE(rate * 2, 28);
  wave.writeUInt16LE(2, 32);
  wave.writeUInt16LE(16, 34);
  wave.write("data", 36);
  wave.writeUInt32LE(pcm.length, 40);
  pcm.copy(wave, 44);
  return wave;
}

export function normalizeReplyWave(wave: Buffer, trimLead = false): Buffer {
  if (
    wave.length < 44 ||
    wave.toString("ascii", 0, 4) !== "RIFF" ||
    wave.toString("ascii", 8, 12) !== "WAVE"
  )
    throw Error("Invalid reply WAV");
  let channels = 0,
    rate = 0,
    data: Buffer | undefined;
  for (let at = 12; at + 8 <= wave.length;) {
    const size = wave.readUInt32LE(at + 4);
    if (at + 8 + size > wave.length) throw Error("Truncated reply WAV");
    const kind = wave.toString("ascii", at, at + 4);
    if (kind === "fmt ") {
      if (
        size < 16 ||
        wave.readUInt16LE(at + 8) !== 1 ||
        wave.readUInt16LE(at + 22) !== 16
      )
        throw Error("Reply WAV requires PCM16");
      channels = wave.readUInt16LE(at + 10);
      rate = wave.readUInt32LE(at + 12);
    }
    if (kind === "data") data = wave.subarray(at + 8, at + 8 + size);
    at += 8 + size + (size & 1);
  }
  if (
    !data ||
    ![1, 2].includes(channels) ||
    rate < 16000 ||
    rate > 192000 ||
    data.length % (2 * channels)
  )
    throw Error("Unsupported reply WAV");
  const frames = data.length / (2 * channels);
  if (!frames) throw Error("Empty reply WAV");
  const count = Math.floor((frames * 16000) / rate);
  const pcm = Buffer.alloc(count * 2);
  // Box integration suppresses aliasing while downsampling; average stereo channels as well.
  for (let i = 0; i < count; i++) {
    const start = (i * rate) / 16000,
      end = Math.min(frames, ((i + 1) * rate) / 16000);
    let sum = 0;
    for (let f = Math.floor(start); f < Math.ceil(end); f++) {
      const weight = Math.min(end, f + 1) - Math.max(start, f);
      for (let c = 0; c < channels; c++)
        sum += (data.readInt16LE((f * channels + c) * 2) * weight) / channels;
    }
    pcm.writeInt16LE(
      Math.round(Math.max(-32768, Math.min(32767, sum / (end - start)))),
      i * 2,
    );
  }
  if (trimLead) {
    // Match the studio's 90 ms breathing room. Preserve silent clips, long
    // pauses and the entire phrase ending. Never trim a second time on replay.
    for (let i = 0; i < Math.min(count, 20000); i++) {
      if (Math.abs(pcm.readInt16LE(i * 2)) < 48) continue;
      return pcmWave(pcm.subarray(2 * Math.max(0, i - 1440)), 16000);
    }
  }
  return pcmWave(pcm, 16000);
}
export function joinReplyWaves(clips: Buffer[]): Buffer {
  return pcmWave(
    Buffer.concat(clips.map((clip) => normalizeReplyWave(clip).subarray(44))),
    16000,
  );
}
