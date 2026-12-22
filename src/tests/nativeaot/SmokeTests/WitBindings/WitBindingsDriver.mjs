// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Runs the component through jco, as the SharedLibrary test does: implements its imports, calls its exports, and checks
// that each resource handle is dropped exactly once.
import { mkdir, readFile, writeFile } from 'node:fs/promises';
import { dirname } from 'node:path';
import { fileURLToPath } from 'node:url';
import { transpile } from '@bytecodealliance/jco';

const symbolDispose = Symbol.dispose ?? Symbol.for('dispose');
const base = import.meta.url;

// The imports of the component.
await writeFile(new URL('./host-counters.mjs', base), `
const symbolDispose = Symbol.dispose ?? Symbol.for('dispose');
export const drops = {};
export const orphans = [];
export class Counter {
    #name; #value; #parent;
    constructor(name, start, parent) { this.#name = name; this.#value = start; this.#parent = parent; drops[name] = 0; }
    increment(by) { return this.#value += by; }
    name() { return this.#name; }
    child(name) { return new Counter(name, 0, this); }
    [symbolDispose]() {
        drops[this.#name]++;
        if (this.#parent && drops[this.#parent.#name]) orphans.push(this.#name);
    }
}
export const sum = counters => counters.reduce((total, counter) => total + counter.increment(0), 0);
export const take = counter => { const value = counter.increment(0); counter[symbolDispose](); return value; };
`);

// Returns what it gets, and counts its calls, so that the values went through C# in both directions.
await writeFile(new URL('./echo.mjs', base), `
export const calls = {};
const echo = name => (...values) => { calls[name] = (calls[name] ?? 0) + 1; return values; };
export const numbers = echo('numbers');
export const others = echo('others');
export const lists = echo('lists');
export const mixed = echo('mixed');
export const shapes = echo('shapes');
export const options = echo('options');
export const results = echo('results');
export const many = (...values) => values.slice(0, 8).join('') + JSON.stringify(values[8]);
export const check = value => {
    if (value < 3) return ['red', 'dark-green', 'blue'][value];
    throw { tag: 'label', val: 'no color ' + value };
};
`);

const { files } = await transpile(await readFile(new URL('./WitBindings.wasm', base)), {
    name: 'wit-bindings',
    typescript: false,
    map: { 'test:wit-bindings/host-counters': './host-counters.mjs', 'test:wit-bindings/echo': './echo.mjs' },
});
for (const [name, content] of Object.entries(files)) {
    // Some of the files are in subdirectories (e.g. "interfaces"), which do not exist yet.
    const file = new URL(name === 'wit-bindings.js' ? './wit-bindings.mjs' : name, base);
    await mkdir(dirname(fileURLToPath(file)), { recursive: true });
    await writeFile(file, content);
}

const { drops, orphans, Counter: HostCounter } = await import(new URL('./host-counters.mjs', base));
const { calls } = await import(new URL('./echo.mjs', base));
const component = await import(new URL('./wit-bindings.mjs', base));

let failures = 0;
// JSON has no text for some of the values.
const format = value => JSON.stringify(value, (_, item) => typeof item === 'bigint' ? `${item}n` : item === undefined ? 'undefined' : ArrayBuffer.isView(item) ? [...item] : item);
function check(actual, expected, what) {
    const ok = format(actual) === format(expected);
    console.log(`${ok ? 'ok' : 'Failed'}: ${what}${ok ? '' : `: ${format(actual)} instead of ${format(expected)}`}`);
    if (!ok) failures++;
}

// Imported resources.
component.dropByDispose();
check(drops['disposed'], 1, 'a disposed handle is dropped once');
component.dropByFinalizer();
check(drops['finalized'], 1, 'a collected handle is dropped once');
component.dropInOrder();
const families = Object.keys(drops).filter(name => /parent|child/.test(name));
check([families.length, families.every(name => drops[name] === 1)], [40, true], 'collected handles that depend on each other are dropped once');
check(orphans, [], 'collected handles are dropped before the ones that they came from');
check(component.passOwnership(), 7, 'an owned handle is passed on');
check(drops['taken'], 1, 'a handle that was passed on is dropped by its new owner only');
check(component.passBorrowed(), 7, 'borrowed handles are lent');
check([drops['borrowed a'], drops['borrowed b']], [1, 1], 'a handle that was lent is dropped once, by its owner');

const lent = new HostCounter('lent', 10);
check(component.keepBorrowed(lent), 11, 'a borrowed handle is usable in the call');
check(component.hasKeptHandle(), false, 'a borrowed handle ends with the call');
check(drops['lent'], 0, 'a borrowed handle is not dropped for its owner');

// Exported resources.
const { counters } = component;
const a = new counters.Counter('a', 1);
const b = new counters.Counter('b', 2);
check([a.increment(4), b.name(), counters.live()], [5, 'b', 2], 'exported counters count');
check(counters.summarize([a, b]), { names: ['a', 'b'], total: 7 }, 'a list of borrowed handles gives a record');
check(counters.summarize([]).total, undefined, 'an option without a value');
const merged = counters.Counter.merge(a, b);
check([merged.name(), merged.increment(0), counters.live()], ['ab', 7, 1], 'handles that are passed to the component are dropped once');
merged[symbolDispose]();
check(counters.live(), 0, 'the last handle runs the destructor');

// Results.
check(component.fail(''), 1, 'a result with a value');
let error;
try { component.fail('failed'); } catch (e) { error = e.payload ?? e; }
check(error, 'failed!', 'a result with an error');

// Values, in both directions.
const { echo } = component;
function checkEcho(name, ...values) {
    check(echo[name](...values), values, name);
    check(calls[name], 1, `${name} called the host`);
    calls[name] = 0;
}
checkEcho('numbers', -128, 255, -32768, 65535, -2147483648, 4294967295, -(2n ** 63n), 2n ** 64n - 1n);
checkEcho('others', 1.5, -Math.PI, '\u{1F600}', true, 'dark-green', { read: true, write: false, execute: true });
checkEcho('lists', new Uint8Array([0, 128, 255]), new BigUint64Array([0n, 2n ** 64n - 1n]), ['a', '\u20AC'], [['a', ''], [], ['\u{1F600}b']]);
checkEcho('lists', new Uint8Array(), new BigUint64Array(), [], []);
// More than the memory that a call starts with.
checkEcho('lists', new Uint8Array(100000).fill(7), new BigUint64Array(5000).fill(9n), Array(3000).fill('x'), Array(500).fill(['some text', 'y'.repeat(2000)]));
checkEcho('mixed', 1.5, 4294967295, 'text', -(2n ** 63n), new Uint16Array([1, 65535]), 255);
checkEcho('mixed', -0.25, 1, '', 1n, new Uint16Array(), 0);
const shapes = [
    { tag: 'empty' },
    { tag: 'dot', val: { x: -5, y: 0.25 } },
    { tag: 'size', val: -1.5 },
    { tag: 'count', val: 2n ** 63n + 1n },
    { tag: 'label', val: 'label' },
    { tag: 'path', val: [{ x: 1, y: 2 }, { x: 3, y: 4.5 }] },
];
for (const shape of shapes) {
    checkEcho('shapes', shape, shapes);
}
const some = val => ({ tag: 'some', val });
checkEcho('options', 0, '', some(0));
checkEcho('options', undefined, undefined, some(undefined));
checkEcho('options', 5, 'five', { tag: 'none' });
checkEcho('results', { tag: 'ok', val: 3 }, [{ tag: 'ok', val: undefined }, { tag: 'err', val: 'blue' }]);
checkEcho('results', { tag: 'err', val: 'no' }, []);
check(echo.many('a', 'b', 'c', 'd', 'e', 'f', 'g', 'h', { x: 1, y: 2.5 }), 'abcdefgh{"x":1,"y":2.5}', 'parameters in memory');
check(echo.check(2), 'blue', 'a result that is an enum');
try { echo.check(3); error = undefined; } catch (e) { error = e.payload ?? e; }
check(error, { tag: 'label', val: 'no color 3' }, 'an error that is a variant');

process.exit(failures === 0 ? 100 : 1);
