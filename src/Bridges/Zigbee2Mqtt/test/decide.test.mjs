// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { test } from 'node:test';
import assert from 'node:assert/strict';

import { decide, targetKey, validateSelect } from '../launcher/decide.mjs';
import { extractError, readConfigAdapter } from '../launcher/main.mjs';

const sonoff = {
  ident: 'usb:10c4:ea60:abc:00', device: '/dev/ttyUSB0', name: 'ttyUSB0', label: 'Sonoff Dongle Plus V2',
  byId: 'usb-Itead_Sonoff_Zigbee_3.0_USB_Dongle_Plus_V2_abc-if00-port0', match: 'known', adapter: 'ember', options: {},
};
const conbee = {
  ident: 'usb:1cf1:0030:DE1:00', device: '/dev/ttyACM0', name: 'ttyACM0', label: 'ConBee II',
  byId: 'usb-dresden_elektronik_ingenieurtechnik_GmbH_ConBee_II_DE1-if00', match: 'known', adapter: 'deconz', options: {},
};
const ch340 = {
  ident: 'usb:1a86:7523:@1-3:00', device: '/dev/ttyUSB1', name: 'ttyUSB1', label: 'USB Serial',
  byId: 'usb-1a86_USB_Serial-if00-port0', match: 'generic', adapter: null, options: {},
};
const esp = { ident: 'usb:303a:1001:x:00', device: '/dev/ttyACM1', name: 'ttyACM1', label: 'ESP', match: 'unknown', adapter: null, options: {} };

test('nothing plugged in → absent', () => {
  assert.deepEqual(decide({ ports: [], selection: null }), { action: 'wait', state: 'absent' });
  assert.deepEqual(decide({ ports: [esp], selection: null }), { action: 'wait', state: 'absent' });
});

test('one fingerprinted stick is taken on its own and remembered', () => {
  const d = decide({ ports: [sonoff], selection: null });
  assert.equal(d.action, 'run');
  assert.equal(d.persist, true);
  assert.equal(d.target.port, '/dev/ttyUSB0');
  assert.equal(d.target.adapter, 'ember');
  assert.equal(d.selection.ident, sonoff.ident);
  assert.equal(d.selection.source, 'auto');
});

test('a fingerprinted stick is still taken when an ESP32 board on a generic chip is plugged in too', () => {
  const d = decide({ ports: [sonoff, ch340], selection: null });
  assert.equal(d.action, 'run');
  assert.equal(d.target.port, '/dev/ttyUSB0');
});

test('generic UART chip alone waits for confirmation', () => {
  assert.deepEqual(decide({ ports: [ch340], selection: null }), { action: 'wait', state: 'candidate', reason: 'confirm' });
});

test('two fingerprinted sticks → the owner chooses', () => {
  assert.deepEqual(decide({ ports: [sonoff, conbee], selection: null }), { action: 'wait', state: 'candidate', reason: 'several' });
});

test('saved stick is found by identity even after ttyUSB renumbering', () => {
  const moved = { ...sonoff, device: '/dev/ttyUSB3', name: 'ttyUSB3' };
  const selection = { kind: 'usb', ident: sonoff.ident, adapter: 'ember' };
  const d = decide({ ports: [moved, conbee], selection });
  assert.equal(d.action, 'run');
  assert.equal(d.persist, false);
  assert.equal(d.target.port, '/dev/ttyUSB3');
});

test('saved stick unplugged → absent; another adapter plugged instead is not swapped in silently', () => {
  const selection = { kind: 'usb', ident: sonoff.ident, adapter: 'ember' };
  assert.deepEqual(decide({ ports: [], selection }), { action: 'wait', state: 'absent' });
  assert.deepEqual(decide({ ports: [conbee], selection }), { action: 'wait', state: 'candidate', reason: 'other-adapter' });
});

test('owner-chosen adapter type wins over the fingerprint', () => {
  const selection = { kind: 'usb', ident: ch340.ident, adapter: 'zstack' };
  const d = decide({ ports: [ch340], selection });
  assert.equal(d.target.adapter, 'zstack');
});

test('network coordinator runs without any USB port', () => {
  const selection = { kind: 'tcp', address: 'tcp://192.168.1.50:6638', adapter: 'zstack' };
  const d = decide({ ports: [], selection });
  assert.equal(d.action, 'run');
  assert.equal(d.target.port, 'tcp://192.168.1.50:6638');
  assert.equal(d.target.adapter, 'zstack');
});

test('ZIGBEE_DEVICE_PATH of an old house counts as confirmation: by-id, ttyUSB and tcp forms', () => {
  const byId = decide({ ports: [ch340], selection: null, hint: '/dev/serial/by-id/usb-1a86_USB_Serial-if00-port0', configAdapter: 'zstack' });
  assert.equal(byId.action, 'run');
  assert.equal(byId.selection.source, 'env');
  assert.equal(byId.target.adapter, 'zstack');

  const tty = decide({ ports: [ch340], selection: null, hint: '/dev/ttyUSB1', configAdapter: 'ember' });
  assert.equal(tty.target.port, '/dev/ttyUSB1');

  const tcp = decide({ ports: [], selection: null, hint: 'tcp://10.0.0.5:6638', configAdapter: 'ember' });
  assert.equal(tcp.target.port, 'tcp://10.0.0.5:6638');
});

test('template placeholder and unknown adapter type do not count as a hint', () => {
  assert.equal(decide({ ports: [ch340], selection: null, hint: '/dev/serial/by-id/change-me' }).action, 'wait');
  assert.equal(decide({ ports: [ch340], selection: null, hint: '/dev/ttyUSB1' }).action, 'wait');
});

test('targetKey changes with port, adapter and options', () => {
  const a = { kind: 'usb', port: '/dev/ttyUSB0', adapter: 'ember', options: {} };
  assert.notEqual(targetKey(a), targetKey({ ...a, adapter: 'zstack' }));
  assert.notEqual(targetKey(a), targetKey({ ...a, options: { rtscts: true } }));
  assert.equal(targetKey(null), '');
});

test('validateSelect: usb from what is plugged in, adapter type required where unknown', () => {
  assert.equal(validateSelect({ kind: 'usb', ident: 'nope' }, [ch340]).error, 'no such port connected');
  assert.match(validateSelect({ kind: 'usb', ident: ch340.ident }, [ch340]).error, /adapter type is required/);
  assert.equal(validateSelect({ kind: 'usb', ident: ch340.ident, adapter: 'zstack' }, [ch340]).selection.adapter, 'zstack');
  assert.equal(validateSelect({ kind: 'usb', ident: sonoff.ident }, [sonoff]).selection.adapter, 'ember');
  assert.match(validateSelect({ kind: 'usb', ident: sonoff.ident, adapter: 'ezsp' }, [sonoff]).error, /adapter must be one of/);
});

test('validateSelect: tcp needs host, port and adapter type', () => {
  assert.equal(validateSelect({ kind: 'tcp', host: 'slzb-06.local', port: 6638, adapter: 'zstack' }, []).selection.address,
    'tcp://slzb-06.local:6638');
  assert.equal(validateSelect({ kind: 'tcp', host: 'fe80::1', port: 6638, adapter: 'ember' }, []).selection.address,
    'tcp://[fe80::1]:6638');
  assert.equal(validateSelect({ kind: 'tcp', host: 'a b', port: 6638, adapter: 'zstack' }, []).error, 'invalid host');
  assert.equal(validateSelect({ kind: 'tcp', host: 'h', port: 70000, adapter: 'zstack' }, []).error, 'invalid port');
  assert.match(validateSelect({ kind: 'tcp', host: 'h', port: 6638 }, []).error, /adapter type is required/);
  assert.match(validateSelect({ kind: 'bluetooth' }, []).error, /kind must be/);
  assert.equal(validateSelect(null, []).error, 'body must be a JSON object');
});

test('readConfigAdapter reads serial.adapter and maps the retired ezsp to ember', () => {
  const yaml = 'version: 4\nserial:\n  port: /dev/ttyUSB0\n  adapter: ember\n  baudrate: 115200\nadvanced:\n  adapter: nope\n';
  assert.equal(readConfigAdapter(yaml), 'ember');
  assert.equal(readConfigAdapter('serial:\n  adapter: "ezsp"\n'), 'ember');
  assert.equal(readConfigAdapter('serial:\n  port: /dev/ttyUSB0\nfrontend:\n  adapter: x\n'), undefined);
});

test('extractError prefers error lines from the tail', () => {
  const tail = ['info: starting', 'error: Failed to init port', 'error: Error: No such file', 'info: exiting'];
  assert.equal(extractError(tail), 'error: Failed to init port\nerror: Error: No such file');
  assert.equal(extractError([]), null);
});
