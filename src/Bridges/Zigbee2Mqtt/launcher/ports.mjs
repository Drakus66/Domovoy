// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

/**
 * Последовательные USB-порты хоста, как их видит контейнер: sysfs в контейнере хостовый, а `/dev` — свой.
 * Здесь: прочитать порты из sysfs, завести для них узлы в своём `/dev` и опознать, что в них воткнуто.
 *
 * Только ttyUSB (major 188) и ttyACM (166): других прав compose контейнеру не даёт (`device_cgroup_rules`).
 */

import { execFileSync } from 'node:child_process';
import { existsSync, readdirSync, readFileSync, realpathSync, statSync, unlinkSync, chmodSync } from 'node:fs';
import { basename, dirname, join } from 'node:path';

const TTY_NAME = /^tty(USB|ACM)\d+$/;

/**
 * Общие USB-UART мосты: на них делают и Zigbee-стики, и платы ESP32, и что угодно ещё. Если отпечаток herdsman
 * не узнал такой порт, стик берётся только после подтверждения владельца (решение 2026-12-13).
 */
export const GENERIC_UART_IDS = new Set([
  '10c4:ea60', '10c4:ea70', '10c4:ea71', // Silicon Labs CP210x
  '1a86:7523', '1a86:55d3', '1a86:55d4', // WCH CH340 / CH9102
  '0403:6001', '0403:6010', '0403:6014', '0403:6015', // FTDI
  '067b:2303', // Prolific
]);

/** Отпечатки herdsman, которым нельзя верить без совпадения пути (так же у herdsman). */
const CONFLICT_PRONE_IDS = new Set(['10c4:ea60']);

function readAttr(dir, name) {
  try {
    return readFileSync(join(dir, name), 'utf8').trim();
  } catch {
    return undefined;
  }
}

/**
 * Порты tty(USB|ACM) из sysfs с атрибутами USB-устройства. Атрибуты ищутся подъёмом от узла tty: первая папка с
 * `bInterfaceNumber` — интерфейс, первая с `idVendor` — само устройство.
 */
export function scanPorts(sysRoot = '/sys') {
  const classDir = join(sysRoot, 'class', 'tty');
  let names;
  try {
    names = readdirSync(classDir).filter((n) => TTY_NAME.test(n)).sort(naturalCompare);
  } catch {
    return [];
  }

  const ports = [];
  for (const name of names) {
    const link = join(classDir, name);
    const dev = readAttr(link, 'dev');
    const m = dev?.match(/^(\d+):(\d+)$/);
    if (!m) continue;

    let usbDir;
    let ifaceNum;
    try {
      let dir = realpathSync(link);
      for (let i = 0; i < 12 && dir !== dirname(dir); i++, dir = dirname(dir)) {
        if (ifaceNum === undefined && existsSync(join(dir, 'bInterfaceNumber'))) ifaceNum = readAttr(dir, 'bInterfaceNumber');
        if (existsSync(join(dir, 'idVendor'))) { usbDir = dir; break; }
      }
    } catch {
      // нет пути — порт без USB-атрибутов, опознать нельзя, но выбрать вручную можно
    }

    const usb = usbDir
      ? {
          vendorId: (readAttr(usbDir, 'idVendor') ?? '').toLowerCase(),
          productId: (readAttr(usbDir, 'idProduct') ?? '').toLowerCase(),
          manufacturer: readAttr(usbDir, 'manufacturer'),
          product: readAttr(usbDir, 'product'),
          serial: readAttr(usbDir, 'serial'),
          busPath: basename(usbDir),
        }
      : null;

    // У usb-serial (ttyUSB) udev добавляет к имени by-id номер порта моста; у ttyACM — нет.
    const portNumber = name.startsWith('ttyUSB') ? (readAttr(join(link, 'device'), 'port_number') ?? '0') : undefined;

    ports.push({
      name,
      device: `/dev/${name}`,
      major: Number(m[1]),
      minor: Number(m[2]),
      usb,
      interface: ifaceNum ?? '00',
      portNumber,
    });
  }
  return ports;
}

function naturalCompare(a, b) {
  return a.localeCompare(b, undefined, { numeric: true });
}

/** Как udev чистит строку для ID_SERIAL: пробелы → `_`, недопустимые символы → `_`. */
function udevClean(s) {
  return s.trim().replace(/\s+/g, '_').replace(/[^0-9A-Za-z#+\-.:=@_]/g, '_');
}

/**
 * Имя ссылки в `/dev/serial/by-id/`, которое дал бы udev на хосте (правила 60-serial): `usb-<ID_SERIAL>-ifNN`
 * и `-portN` для usb-serial. Нужно, чтобы опознать порт по `ZIGBEE_DEVICE_PATH` старых домов и чтобы
 * регулярные выражения отпечатков herdsman (они написаны по этим именам) сработали без udev в контейнере.
 */
export function byIdName(port) {
  if (!port.usb) return undefined;
  const { vendorId, productId, manufacturer, product, serial } = port.usb;
  const vendor = manufacturer ? udevClean(manufacturer) : vendorId;
  const model = product ? udevClean(product) : productId;
  const idSerial = serial ? `${vendor}_${model}_${udevClean(serial)}` : `${vendor}_${model}`;
  const iface = String(port.interface).padStart(2, '0');
  return `usb-${idSerial}-if${iface}${port.portNumber !== undefined ? `-port${port.portNumber}` : ''}`;
}

/**
 * Стабильный идентификатор порта: не `ttyUSBn` (номер плавает между подключениями), а устройство и интерфейс.
 * Без серийного номера — физический USB-порт хоста (`1-1.2`), он стабилен, пока стик в том же гнезде.
 */
export function portIdent(port) {
  if (!port.usb) return `tty:${port.name}`;
  const { vendorId, productId, serial, busPath } = port.usb;
  return `usb:${vendorId}:${productId}:${serial || `@${busPath}`}:${port.interface}`;
}

/**
 * Загрузить сопоставление по отпечаткам из herdsman, который лежит в образе Zigbee2MQTT. Свою таблицу не держим:
 * она бы отставала от версии Z2M. Если модуля нет или API другой — null, и все порты идут «на подтверждение».
 */
export async function loadHerdsmanMatcher(appDir = '/app') {
  try {
    const { createRequire } = await import('node:module');
    const req = createRequire(join(appDir, 'package.json'));
    const discovery = req('zigbee-herdsman/dist/adapter/adapterDiscovery');
    if (typeof discovery.findUsbAdapterBestMatch !== 'function') return null;
    return (portInfo) => {
      const conflictProne = CONFLICT_PRONE_IDS.has(`${portInfo.vendorId}:${portInfo.productId}`);
      const found = discovery.findUsbAdapterBestMatch(undefined, portInfo, false, conflictProne);
      if (!found) return null;
      const [adapter, [, , entry]] = found;
      return { adapter, options: entry?.options ?? {} };
    };
  } catch {
    return null;
  }
}

/**
 * Что воткнуто в порт: `known` — отпечаток herdsman узнал Zigbee-адаптер (тип известен, можно брать без
 * вопросов); `generic` — общий USB-UART мост, нужен выбор владельца; `unknown` — прочее (ESP32 с родным USB,
 * модемы), выбирается только вручную.
 */
export function classifyPort(port, matcher) {
  const byId = byIdName(port);
  const usb = port.usb;
  const vidPid = usb ? `${usb.vendorId}:${usb.productId}` : undefined;
  let match = null;
  if (matcher && usb?.vendorId && usb?.productId) {
    try {
      match = matcher({
        path: byId ? `/dev/serial/by-id/${byId}` : port.device,
        pnpId: byId,
        vendorId: usb.vendorId,
        productId: usb.productId,
        manufacturer: usb.manufacturer,
        serialNumber: usb.serial,
      });
    } catch {
      match = null;
    }
  }

  const kind = match ? 'known' : vidPid && GENERIC_UART_IDS.has(vidPid) ? 'generic' : 'unknown';
  const label = usb?.product || usb?.manufacturer || vidPid || port.name;
  return {
    ident: portIdent(port),
    device: port.device,
    name: port.name,
    byId,
    label,
    vendorId: usb?.vendorId,
    productId: usb?.productId,
    manufacturer: usb?.manufacturer,
    product: usb?.product,
    serial: usb?.serial,
    match: kind,
    adapter: match?.adapter ?? null,
    options: match?.options ?? {},
  };
}

/** Разложить `st_rdev` Linux на major/minor (glibc `gnu_dev_major/minor`). */
function splitRdev(rdev) {
  const r = BigInt(rdev);
  const major = Number(((r >> 8n) & 0xfffn) | ((r >> 32n) & ~0xfffn));
  const minor = Number((r & 0xffn) | ((r >> 12n) & ~0xffn));
  return { major, minor };
}

/**
 * Привести узлы tty(USB|ACM) в своём `/dev` к списку портов: создать недостающие (`mknod`, права на это даёт
 * `CAP_MKNOD` по умолчанию, на чтение-запись — `device_cgroup_rules`), пересоздать с другим номером, убрать
 * исчезнувшие. Возвращает список сделанного — для журнала.
 */
export function syncDeviceNodes(ports, { devRoot = '/dev', mknod = defaultMknod } = {}) {
  const changes = [];
  const wanted = new Map(ports.map((p) => [p.name, p]));

  for (const port of ports) {
    const path = join(devRoot, port.name);
    let ok = false;
    try {
      const st = statSync(path);
      if (st.isCharacterDevice()) {
        const { major, minor } = splitRdev(st.rdev);
        ok = major === port.major && minor === port.minor;
      }
      if (!ok) unlinkSync(path);
    } catch {
      // нет узла — создадим
    }
    if (ok) continue;
    try {
      mknod(path, port.major, port.minor);
      chmodSync(path, 0o660);
      changes.push(`+${port.name} (${port.major}:${port.minor})`);
    } catch (err) {
      changes.push(`!${port.name}: ${err.message}`);
    }
  }

  let existing = [];
  try {
    existing = readdirSync(devRoot).filter((n) => TTY_NAME.test(n));
  } catch {
    // нет каталога — нечего чистить
  }
  for (const name of existing) {
    if (wanted.has(name)) continue;
    try {
      unlinkSync(join(devRoot, name));
      changes.push(`-${name}`);
    } catch (err) {
      changes.push(`!-${name}: ${err.message}`);
    }
  }
  return changes;
}

function defaultMknod(path, major, minor) {
  execFileSync('mknod', [path, 'c', String(major), String(minor)], { stdio: 'pipe' });
}
