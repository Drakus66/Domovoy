// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { existsSync, mkdirSync, mkdtempSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';

import { byIdName, classifyPort, loadHerdsmanMatcher, portIdent, scanPorts, syncDeviceNodes } from '../launcher/ports.mjs';

function link(target, path) {
  symlinkSync(resolve(target), path, 'dir');
}

// Имена sysfs содержат «:» (`1-1:1.0`), на Windows такой файл не создать; запускатель и так только для Linux.
const linuxOnly = { skip: process.platform === 'win32' && 'sysfs layout needs Linux file names' };

function files(dir, attrs) {
  mkdirSync(dir, { recursive: true });
  for (const [k, v] of Object.entries(attrs)) writeFileSync(join(dir, k), `${v}\n`);
}

/** Дерево sysfs как у ядра: class/tty/<name> → devices/…/<usb>/<iface>/[<port>/tty/]<name>. */
function fakeSys() {
  const root = mkdtempSync(join(tmpdir(), 'sysfs-'));
  const classTty = join(root, 'class', 'tty');
  mkdirSync(classTty, { recursive: true });

  // Sonoff ZBDongle-E V2 на CP2102N (usb-serial → ttyUSB, с port_number)
  const sonoff = join(root, 'devices', 'pci0', 'usb1', '1-1');
  files(sonoff, {
    idVendor: '10c4', idProduct: 'ea60', manufacturer: 'Itead',
    product: 'Sonoff Zigbee 3.0 USB Dongle Plus V2', serial: '6678079391c2ef11acf3c9138148b910',
  });
  files(join(sonoff, '1-1:1.0'), { bInterfaceNumber: '00' });
  files(join(sonoff, '1-1:1.0', 'ttyUSB0'), { port_number: '0' });
  const sonoffTty = join(sonoff, '1-1:1.0', 'ttyUSB0', 'tty', 'ttyUSB0');
  files(sonoffTty, { dev: '188:0' });
  link(join(sonoff, '1-1:1.0', 'ttyUSB0'), join(sonoffTty, 'device'));
  link(sonoffTty, join(classTty, 'ttyUSB0'));

  // ConBee II (CDC ACM → ttyACM, без port_number)
  const conbee = join(root, 'devices', 'pci0', 'usb1', '1-2');
  files(conbee, {
    idVendor: '1cf1', idProduct: '0030', manufacturer: 'dresden elektronik ingenieurtechnik GmbH',
    product: 'ConBee II', serial: 'DE2132111',
  });
  files(join(conbee, '1-2:1.0'), { bInterfaceNumber: '00' });
  const conbeeTty = join(conbee, '1-2:1.0', 'tty', 'ttyACM0');
  files(conbeeTty, { dev: '166:0' });
  link(join(conbee, '1-2:1.0'), join(conbeeTty, 'device'));
  link(conbeeTty, join(classTty, 'ttyACM0'));

  // CH340 без серийного номера (плата ESP32 или неопознанный стик)
  const ch340 = join(root, 'devices', 'pci0', 'usb1', '1-3');
  files(ch340, { idVendor: '1a86', idProduct: '7523', product: 'USB Serial' });
  files(join(ch340, '1-3:1.0'), { bInterfaceNumber: '00' });
  files(join(ch340, '1-3:1.0', 'ttyUSB1'), { port_number: '0' });
  const chTty = join(ch340, '1-3:1.0', 'ttyUSB1', 'tty', 'ttyUSB1');
  files(chTty, { dev: '188:1' });
  link(join(ch340, '1-3:1.0', 'ttyUSB1'), join(chTty, 'device'));
  link(chTty, join(classTty, 'ttyUSB1'));

  // Прочее, что лежит в class/tty и не наше
  files(join(root, 'devices', 'platform', 'serial8250', 'tty', 'ttyS0'), { dev: '4:64' });
  link(join(root, 'devices', 'platform', 'serial8250', 'tty', 'ttyS0'), join(classTty, 'ttyS0'));
  return root;
}

test('scanPorts reads ttyUSB/ttyACM with their USB attributes and skips the rest', linuxOnly, () => {
  const ports = scanPorts(fakeSys());
  assert.deepEqual(ports.map((p) => p.name), ['ttyACM0', 'ttyUSB0', 'ttyUSB1']);

  const sonoff = ports.find((p) => p.name === 'ttyUSB0');
  assert.equal(sonoff.major, 188);
  assert.equal(sonoff.minor, 0);
  assert.equal(sonoff.usb.vendorId, '10c4');
  assert.equal(sonoff.usb.serial, '6678079391c2ef11acf3c9138148b910');
  assert.equal(sonoff.interface, '00');
  assert.equal(sonoff.portNumber, '0');

  const conbee = ports.find((p) => p.name === 'ttyACM0');
  assert.equal(conbee.major, 166);
  assert.equal(conbee.portNumber, undefined);
  assert.equal(conbee.usb.busPath, '1-2');
});

test('scanPorts returns nothing when sysfs has no tty class', () => {
  assert.deepEqual(scanPorts(join(tmpdir(), 'no-such-sysfs')), []);
});

test('byIdName matches the name udev gives on the host', linuxOnly, () => {
  const ports = scanPorts(fakeSys());
  assert.equal(
    byIdName(ports.find((p) => p.name === 'ttyUSB0')),
    'usb-Itead_Sonoff_Zigbee_3.0_USB_Dongle_Plus_V2_6678079391c2ef11acf3c9138148b910-if00-port0',
  );
  assert.equal(
    byIdName(ports.find((p) => p.name === 'ttyACM0')),
    'usb-dresden_elektronik_ingenieurtechnik_GmbH_ConBee_II_DE2132111-if00',
  );
  assert.equal(byIdName(ports.find((p) => p.name === 'ttyUSB1')), 'usb-1a86_USB_Serial-if00-port0');
});

test('portIdent is stable across ttyUSB renumbering and falls back to the USB socket without a serial', linuxOnly, () => {
  const ports = scanPorts(fakeSys());
  assert.equal(portIdent(ports.find((p) => p.name === 'ttyUSB0')), 'usb:10c4:ea60:6678079391c2ef11acf3c9138148b910:00');
  assert.equal(portIdent(ports.find((p) => p.name === 'ttyUSB1')), 'usb:1a86:7523:@1-3:00');
});

test('classifyPort: fingerprint → known, generic UART → generic, the rest → unknown', linuxOnly, () => {
  const ports = scanPorts(fakeSys());
  const matcher = (info) => (info.vendorId === '1cf1' ? { adapter: 'deconz', options: {} } : null);
  const byName = Object.fromEntries(ports.map((p) => [p.name, classifyPort(p, matcher)]));
  assert.equal(byName.ttyACM0.match, 'known');
  assert.equal(byName.ttyACM0.adapter, 'deconz');
  assert.equal(byName.ttyUSB0.match, 'generic');
  assert.equal(byName.ttyUSB0.adapter, null);
  assert.equal(byName.ttyUSB0.label, 'Sonoff Zigbee 3.0 USB Dongle Plus V2');

  const esp = classifyPort({ name: 'ttyACM1', device: '/dev/ttyACM1', major: 166, minor: 1, interface: '00',
    usb: { vendorId: '303a', productId: '1001', product: 'USB JTAG/serial debug unit', busPath: '1-4' } }, matcher);
  assert.equal(esp.match, 'unknown');
});

test('classifyPort without a matcher sends every UART stick to confirmation', linuxOnly, () => {
  const ports = scanPorts(fakeSys());
  const conbee = classifyPort(ports.find((p) => p.name === 'ttyACM0'), null);
  assert.equal(conbee.match, 'unknown'); // 1cf1 — не общий UART: без отпечатков только вручную
  const sonoff = classifyPort(ports.find((p) => p.name === 'ttyUSB0'), null);
  assert.equal(sonoff.match, 'generic');
});

test('classifyPort with the real zigbee-herdsman fingerprints (inside the Zigbee2MQTT image)', linuxOnly, async (t) => {
  const matcher = await loadHerdsmanMatcher('/app');
  if (!matcher) {
    t.skip('zigbee-herdsman is not available outside the Zigbee2MQTT image');
    return;
  }
  const ports = scanPorts(fakeSys());
  const byName = Object.fromEntries(ports.map((p) => [p.name, classifyPort(p, matcher)]));
  assert.equal(byName.ttyUSB0.match, 'known');
  assert.equal(byName.ttyUSB0.adapter, 'ember');
  assert.equal(byName.ttyACM0.match, 'known');
  assert.equal(byName.ttyACM0.adapter, 'deconz');
  assert.equal(byName.ttyUSB1.match, 'generic');
});

test('syncDeviceNodes creates missing nodes and removes vanished ones', () => {
  const dev = mkdtempSync(join(tmpdir(), 'dev-'));
  writeFileSync(join(dev, 'ttyUSB7'), ''); // осталось от вынутого стика
  writeFileSync(join(dev, 'null'), '');
  const made = [];
  const mknod = (path, major, minor) => {
    made.push([path, major, minor]);
    writeFileSync(path, ''); // обычный файл вместо узла: проверяем решения, а не ядро
  };
  const changes = syncDeviceNodes([{ name: 'ttyUSB0', major: 188, minor: 0 }], { devRoot: dev, mknod });
  assert.deepEqual(made, [[join(dev, 'ttyUSB0'), 188, 0]]);
  assert.ok(changes.includes('-ttyUSB7'));
  assert.equal(existsSync(join(dev, 'ttyUSB7')), false);
  assert.equal(existsSync(join(dev, 'null')), true);
});
