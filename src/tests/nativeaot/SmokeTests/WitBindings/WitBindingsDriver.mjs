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
export class Counter {
    #name; #value;
    constructor(name, start) { this.#name = name; this.#value = start; drops[name] = 0; }
    increment(by) { return this.#value += by; }
    name() { return this.#name; }
    [symbolDispose]() { drops[this.#name]++; }
}
export const sum = counters => counters.reduce((total, counter) => total + counter.increment(0), 0);
export const take = counter => { const value = counter.increment(0); counter[symbolDispose](); return value; };
`);

const { files } = await transpile(await readFile(new URL('./WitBindings.wasm', base)), {
    name: 'wit-bindings',
    typescript: false,
    map: { 'test:wit-bindings/host-counters': './host-counters.mjs' },
});
for (const [name, content] of Object.entries(files)) {
    // Some of the files are in subdirectories (e.g. "interfaces"), which do not exist yet.
    const file = new URL(name === 'wit-bindings.js' ? './wit-bindings.mjs' : name, base);
    await mkdir(dirname(fileURLToPath(file)), { recursive: true });
    await writeFile(file, content);
}

const { drops, Counter: HostCounter } = await import(new URL('./host-counters.mjs', base));
const component = await import(new URL('./wit-bindings.mjs', base));

let failures = 0;
function check(actual, expected, what) {
    const ok = JSON.stringify(actual) === JSON.stringify(expected);
    console.log(`${ok ? 'ok' : 'Failed'}: ${what}${ok ? '' : `: ${JSON.stringify(actual)} instead of ${JSON.stringify(expected)}`}`);
    if (!ok) failures++;
}

// Imported resources.
component.dropByDispose();
check(drops['disposed'], 1, 'a disposed handle is dropped once');
component.dropByFinalizer();
check(drops['finalized'], 1, 'a collected handle is dropped once');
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

process.exit(failures === 0 ? 100 : 1);
