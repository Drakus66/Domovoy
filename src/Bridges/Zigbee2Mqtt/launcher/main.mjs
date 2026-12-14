// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

/**
 * Запускатель Zigbee2MQTT: контейнер живёт всегда, а сам Z2M стартует, когда найден координатор, и
 * останавливается, когда его вынули. План и решения — memory-bank/zigbee/plugAndPlayPlan.md.
 *
 * Цикл раз в 2 с: порты из sysfs → узлы в /dev → опознание → decide() → запустить/остановить ребёнка.
 * Команды из шлюза (выбор, «забыть», перезапуск) приходят по HTTP и идут через ту же очередь, что и цикл.
 */

import { spawn } from 'node:child_process';
import { createServer } from 'node:http';
import { readFileSync, renameSync, unlinkSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';

import { classifyPort, loadHerdsmanMatcher, scanPorts, syncDeviceNodes } from './ports.mjs';
import { decide, targetKey, validateSelect } from './decide.mjs';

const APP_DIR = process.env.Z2M_APP_DIR || '/app';
const DATA_DIR = process.env.ZIGBEE2MQTT_DATA || join(APP_DIR, 'data');
const SELECTION_FILE = join(DATA_DIR, 'domovoy-adapter.json');
const CONFIG_FILE = join(DATA_DIR, 'configuration.yaml');
const API_PORT = Number(process.env.LAUNCHER_PORT || 8099);
const SYS_ROOT = process.env.LAUNCHER_SYS_ROOT || '/sys';
const DEV_ROOT = process.env.LAUNCHER_DEV_ROOT || '/dev';
const VERSION = process.env.LAUNCHER_VERSION || 'dev';

const SCAN_INTERVAL_MS = 2_000;
const BACKOFF_MIN_MS = 5_000;
const BACKOFF_MAX_MS = 60_000;
const STOP_GRACE_MS = 20_000;
const TAIL_LINES = 40;

const ANSI = /\u001b\[[0-9;]*m/g;

function log(msg) {
  console.log(`[launcher] ${msg}`);
}

function readJson(file) {
  try {
    return JSON.parse(readFileSync(file, 'utf8'));
  } catch {
    return null;
  }
}

function writeJsonAtomic(file, value) {
  const tmp = `${file}.tmp`;
  writeFileSync(tmp, JSON.stringify(value, null, 2));
  renameSync(tmp, file);
}

/** `serial.adapter` из configuration.yaml — подсказка типа для неопознанного стика. Без YAML-парсера: одно поле. */
export function readConfigAdapter(text) {
  const block = text.match(/^serial:[^\n]*\n((?:[ \t]+[^\n]*\n?)*)/m);
  const m = block?.[1].match(/^[ \t]+adapter:[ \t]*['"]?([A-Za-z]+)['"]?/m);
  if (!m) return undefined;
  return m[1] === 'ezsp' ? 'ember' : m[1];
}

function configAdapter() {
  try {
    return readConfigAdapter(readFileSync(CONFIG_FILE, 'utf8'));
  } catch {
    return undefined;
  }
}

function z2mVersion() {
  return readJson(join(APP_DIR, 'package.json'))?.version ?? null;
}

/** Самые содержательные строки ошибки из хвоста вывода Z2M. */
export function extractError(tail) {
  const errors = tail.filter((l) => /error/i.test(l));
  const pick = errors.length ? errors.slice(-3) : tail.slice(-3);
  return pick.join('\n').slice(0, 1500) || null;
}

class Launcher {
  constructor(matcher) {
    this.matcher = matcher;
    this.selection = readJson(SELECTION_FILE);
    this.ports = [];
    this.status = 'absent';
    this.reason = undefined;
    this.since = new Date().toISOString();
    this.error = null;
    this.target = null;
    this.child = null;
    this.childKey = '';
    this.childExit = null;
    this.stopping = false;
    this.backoffMs = BACKOFF_MIN_MS;
    this.retryAt = 0;
    this.failedKey = '';
    this.tail = [];
    this.queue = Promise.resolve();
    this.shuttingDown = false;
  }

  /** Всё, что меняет состояние, — по одному: цикл и команды HTTP не должны перебивать друг друга. */
  enqueue(fn) {
    const next = this.queue.then(fn, fn);
    this.queue = next.catch((err) => log(`error: ${err?.stack ?? err}`));
    return next;
  }

  setStatus(status, reason) {
    if (status !== this.status || reason !== this.reason) {
      log(`state ${this.status} → ${status}${reason ? ` (${reason})` : ''}`);
      this.status = status;
      this.reason = reason;
      this.since = new Date().toISOString();
    }
  }

  async tick() {
    if (this.shuttingDown) return;
    const raw = scanPorts(SYS_ROOT);
    const changes = syncDeviceNodes(raw, { devRoot: DEV_ROOT });
    if (changes.length) log(`device nodes: ${changes.join(', ')}`);
    this.ports = raw.map((p) => classifyPort(p, this.matcher));

    const decision = decide({
      ports: this.ports,
      selection: this.selection,
      hint: process.env.ZIGBEE_DEVICE_PATH,
      configAdapter: configAdapter(),
    });

    if (decision.action === 'run') {
      if (decision.persist) {
        writeJsonAtomic(SELECTION_FILE, decision.selection);
        log(`selected ${decision.selection.label} (${decision.selection.source})`);
      }
      this.selection = decision.selection;
      await this.ensureRunning(decision.target);
      return;
    }

    await this.stopChild();
    // Стика нет — следующее подключение должно стартовать сразу, а не ждать паузы после прошлой ошибки.
    this.backoffMs = BACKOFF_MIN_MS;
    this.retryAt = 0;
    this.failedKey = '';
    this.error = null;
    this.target = null;
    this.setStatus(decision.state, decision.reason);
  }

  async ensureRunning(target) {
    const key = targetKey(target);
    if (this.child && this.childKey === key) return;
    if (this.child) await this.stopChild();
    if (key === this.failedKey && Date.now() < this.retryAt) {
      this.setStatus('failed');
      return;
    }
    this.startChild(target, key);
  }

  startChild(target, key) {
    const env = {
      ...process.env,
      ZIGBEE2MQTT_CONFIG_SERIAL_PORT: target.port,
      ZIGBEE2MQTT_CONFIG_SERIAL_ADAPTER: target.adapter,
      // Без configuration.yaml Z2M 2.x поднимает страницу первичной настройки и ждёт человека; адрес брокера и
      // учётка приходят из окружения, поэтому достаточно минимальных значений по умолчанию.
      Z2M_ONBOARD_NO_SERVER: '1',
    };
    if (target.options?.rtscts !== undefined) env.ZIGBEE2MQTT_CONFIG_SERIAL_RTSCTS = String(target.options.rtscts);
    if (target.options?.baudRate !== undefined) env.ZIGBEE2MQTT_CONFIG_SERIAL_BAUDRATE = String(target.options.baudRate);
    delete env.ZIGBEE_DEVICE_PATH;

    log(`starting Zigbee2MQTT on ${target.port} (adapter ${target.adapter})`);
    this.tail = [];
    this.error = null;
    this.target = target;
    this.childKey = key;
    this.setStatus('starting');

    const child = spawn(process.execPath, ['index.js'], { cwd: APP_DIR, env, stdio: ['ignore', 'pipe', 'pipe'] });
    this.child = child;
    this.childExit = new Promise((resolve) => child.once('exit', (code, signal) => resolve({ code, signal })));

    const onData = (stream) => (chunk) => {
      stream.write(chunk);
      for (const line of chunk.toString().split(/\r?\n/)) {
        const clean = line.replace(ANSI, '').trim();
        if (!clean) continue;
        this.tail.push(clean);
        if (this.tail.length > TAIL_LINES) this.tail.shift();
        if (/Zigbee2MQTT started/i.test(clean) && this.child === child) {
          this.backoffMs = BACKOFF_MIN_MS;
          this.failedKey = '';
          this.setStatus('running');
        }
      }
    };
    child.stdout.on('data', onData(process.stdout));
    child.stderr.on('data', onData(process.stderr));

    child.once('exit', (code, signal) => {
      if (this.child !== child) return;
      this.child = null;
      this.childKey = '';
      if (this.stopping || this.shuttingDown) return;
      // Код 2 — «Adapter disconnected» (Z2M 2.x): стик вынули, следующий цикл увидит это и перейдёт в absent.
      this.error = extractError(this.tail) ?? `Zigbee2MQTT exited with code ${code ?? signal}`;
      this.failedKey = key;
      this.retryAt = Date.now() + this.backoffMs;
      log(`Zigbee2MQTT exited (${code ?? signal}); retry in ${Math.round(this.backoffMs / 1000)} s`);
      this.backoffMs = Math.min(this.backoffMs * 2, BACKOFF_MAX_MS);
      this.setStatus('failed');
      void this.enqueue(() => this.tick());
    });
  }

  async stopChild() {
    const child = this.child;
    if (!child) return;
    this.stopping = true;
    log('stopping Zigbee2MQTT');
    child.kill('SIGTERM');
    const timer = setTimeout(() => child.kill('SIGKILL'), STOP_GRACE_MS);
    try {
      await this.childExit;
    } finally {
      clearTimeout(timer);
      this.stopping = false;
      if (this.child === child) {
        this.child = null;
        this.childKey = '';
      }
    }
  }

  async select(body) {
    const result = validateSelect(body, this.ports);
    if (result.error) return { status: 400, body: { error: result.error } };
    writeJsonAtomic(SELECTION_FILE, result.selection);
    this.selection = result.selection;
    this.failedKey = '';
    this.retryAt = 0;
    this.backoffMs = BACKOFF_MIN_MS;
    log(`selected ${result.selection.label} by the owner`);
    await this.tick();
    return { status: 200, body: this.view() };
  }

  async forget() {
    try {
      unlinkSync(SELECTION_FILE);
    } catch {
      // уже нет
    }
    this.selection = null;
    await this.stopChild();
    log('selection forgotten');
    await this.tick();
    return { status: 200, body: this.view() };
  }

  async restart() {
    this.failedKey = '';
    this.retryAt = 0;
    this.backoffMs = BACKOFF_MIN_MS;
    await this.stopChild();
    await this.tick();
    return { status: 200, body: this.view() };
  }

  view() {
    const sel = this.selection;
    const selectedPresent = sel?.kind === 'tcp'
      || (sel?.kind === 'usb' && this.ports.some((p) => p.ident === sel.ident || (sel.byId && p.byId === sel.byId)));
    return {
      state: this.status,
      reason: this.reason ?? null,
      since: this.since,
      selected: sel
        ? {
            kind: sel.kind,
            label: sel.label ?? null,
            adapter: sel.adapter ?? null,
            ident: sel.ident ?? null,
            address: sel.address ?? null,
            source: sel.source ?? null,
            present: Boolean(selectedPresent),
          }
        : null,
      port: this.target?.port ?? null,
      candidates: this.ports.map((p) => ({
        ident: p.ident,
        device: p.device,
        label: p.label,
        manufacturer: p.manufacturer ?? null,
        product: p.product ?? null,
        vendorId: p.vendorId ?? null,
        productId: p.productId ?? null,
        match: p.match,
        adapter: p.adapter,
      })),
      error: this.status === 'failed' ? this.error : null,
      retryAt: this.status === 'failed' && this.retryAt ? new Date(this.retryAt).toISOString() : null,
      configAdapter: configAdapter() ?? null,
      launcherVersion: VERSION,
      zigbee2mqttVersion: z2mVersion(),
    };
  }

  async shutdown() {
    this.shuttingDown = true;
    await this.stopChild();
  }
}

function readBody(req, limit = 4096) {
  return new Promise((resolve, reject) => {
    let size = 0;
    const chunks = [];
    req.on('data', (c) => {
      size += c.length;
      if (size > limit) {
        reject(Object.assign(new Error('body too large'), { status: 413 }));
        req.destroy();
        return;
      }
      chunks.push(c);
    });
    req.on('end', () => {
      const text = Buffer.concat(chunks).toString('utf8');
      if (!text) return resolve({});
      try {
        resolve(JSON.parse(text));
      } catch {
        reject(Object.assign(new Error('invalid JSON'), { status: 400 }));
      }
    });
    req.on('error', reject);
  });
}

function send(res, status, body) {
  const json = JSON.stringify(body);
  res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store' });
  res.end(json);
}

function serve(launcher) {
  const server = createServer(async (req, res) => {
    try {
      const url = new URL(req.url ?? '/', 'http://launcher');
      if (req.method === 'GET' && url.pathname === '/health') return send(res, 200, { ok: true });
      if (req.method === 'GET' && url.pathname === '/state') return send(res, 200, launcher.view());
      if (req.method === 'POST' && url.pathname === '/select') {
        const body = await readBody(req);
        const r = await launcher.enqueue(() => launcher.select(body));
        return send(res, r.status, r.body);
      }
      if (req.method === 'POST' && url.pathname === '/forget') {
        const r = await launcher.enqueue(() => launcher.forget());
        return send(res, r.status, r.body);
      }
      if (req.method === 'POST' && url.pathname === '/restart') {
        const r = await launcher.enqueue(() => launcher.restart());
        return send(res, r.status, r.body);
      }
      return send(res, 404, { error: 'not found' });
    } catch (err) {
      return send(res, err?.status ?? 500, { error: err?.message ?? 'internal error' });
    }
  });
  server.listen(API_PORT, () => log(`API on :${API_PORT}`));
  return server;
}

async function main() {
  const matcher = await loadHerdsmanMatcher(APP_DIR);
  log(`Domovoy Zigbee launcher ${VERSION}; Zigbee2MQTT ${z2mVersion() ?? '?'}; `
    + `adapter fingerprints ${matcher ? 'from zigbee-herdsman' : 'unavailable — every port needs confirmation'}`);

  const launcher = new Launcher(matcher);
  const server = serve(launcher);
  await launcher.enqueue(() => launcher.tick());
  const timer = setInterval(() => void launcher.enqueue(() => launcher.tick()), SCAN_INTERVAL_MS);

  const stop = async (signal) => {
    log(`${signal}: shutting down`);
    clearInterval(timer);
    server.close();
    await launcher.enqueue(() => launcher.shutdown());
    process.exit(0);
  };
  process.once('SIGTERM', () => void stop('SIGTERM'));
  process.once('SIGINT', () => void stop('SIGINT'));
}

// Импорт из тестов не должен поднимать запускатель — только прямой запуск `node main.mjs`.
if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  void main();
}
