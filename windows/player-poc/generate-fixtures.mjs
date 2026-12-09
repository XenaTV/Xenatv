import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.dirname(fileURLToPath(import.meta.url));
const out = path.join(root, 'fixtures');
fs.mkdirSync(out, { recursive: true });

const sampleRate = 44_100;
const seconds = 3;
const samples = sampleRate * seconds;
const data = Buffer.alloc(samples * 2);
for (let i = 0; i < samples; i++) {
  const envelope = Math.min(1, i / 2205, (samples - i) / 2205);
  const value = Math.round(Math.sin((2 * Math.PI * 440 * i) / sampleRate) * 5000 * envelope);
  data.writeInt16LE(value, i * 2);
}
const wav = Buffer.alloc(44 + data.length);
wav.write('RIFF', 0); wav.writeUInt32LE(36 + data.length, 4); wav.write('WAVE', 8);
wav.write('fmt ', 12); wav.writeUInt32LE(16, 16); wav.writeUInt16LE(1, 20); wav.writeUInt16LE(1, 22);
wav.writeUInt32LE(sampleRate, 24); wav.writeUInt32LE(sampleRate * 2, 28); wav.writeUInt16LE(2, 32); wav.writeUInt16LE(16, 34);
wav.write('data', 36); wav.writeUInt32LE(data.length, 40); data.copy(wav, 44);

const files = new Map([
  ['xenatv-poc.wav', wav],
  ['xenatv-poc.srt', Buffer.from('1\n00:00:00,000 --> 00:00:01,500\nXenaTV local PoC subtitle\n', 'utf8')],
  ['xenatv-poc.vtt', Buffer.from('WEBVTT\n\n00:00:00.000 --> 00:00:01.500\nXenaTV local PoC subtitle\n', 'utf8')],
]);
for (const [name, contents] of files) {
  const file = path.join(out, name);
  fs.writeFileSync(file, contents, { flag: 'wx' });
  console.log(`${file} (${contents.length} bytes)`);
}
console.log('Synthetic fixtures only; no network access or private source data used.');
