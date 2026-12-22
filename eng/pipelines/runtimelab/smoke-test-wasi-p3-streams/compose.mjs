// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Joins two components: node compose.mjs <client> <peer> <interface> <output>. The peer exports the interface, and the
// client imports it. The result has the other imports of the client, which have to include the ones
// of the peer, and its export "wasi:cli/run". The format is described by "Binary.md" of the component model.
import { readFileSync, writeFileSync } from "node:fs";

const [clientPath, peerPath, interfaceName, outputPath] = process.argv.slice(2);
const Section = { component: 4, instance: 5, alias: 6, type: 7, import: 10, export: 11 };
const SortInstance = 5;

function readNumber(bytes, at) {
    let value = 0;
    for (let shift = 0; ; shift += 7) {
        const byte = bytes[at++];
        value += (byte & 0x7f) * 2 ** shift;
        if (byte < 0x80) return [value, at];
    }
}

function number(value) {
    const bytes = [];
    do {
        bytes.push((value % 128) | (value >= 128 ? 0x80 : 0));
        value = Math.floor(value / 128);
    } while (value > 0);
    return Buffer.from(bytes);
}

const name = text => Buffer.concat([number(Buffer.byteLength(text)), Buffer.from(text)]);
const list = items => Buffer.concat([number(items.length), ...items]);
const section = (id, content) => Buffer.concat([Buffer.from([id]), number(content.length), content]);

// Reads the sections up to the last import, and the names of the imported instances. Leaves out the import of an interface;
// the aliases of the instances after it then have the number before.
function readImports(bytes, omitted) {
    const sections = [];
    const instances = [];
    let omittedIndex = -1;
    let end = 0;
    const readName = at => {
        const [length, start] = readNumber(bytes, at);
        return [bytes.toString("utf8", start, start + length), start + length];
    };
    for (let at = 8; at < bytes.length;) {
        const id = bytes[at];
        const [size, start] = readNumber(bytes, at + 1);
        const next = start + size;
        const items = [];
        if (id === Section.import) {
            let [count, position] = readNumber(bytes, start);
            for (; count > 0; count--) {
                const itemStart = position;
                let itemName;
                [itemName, position] = readName(position + 1);
                if (bytes[itemStart] > 1 || bytes[position] !== SortInstance) throw new Error(`The import ${itemName} is not an interface`);
                [, position] = readNumber(bytes, position + 1);
                if (itemName === omitted) {
                    omittedIndex = instances.length;
                } else {
                    items.push(bytes.subarray(itemStart, position));
                    instances.push(itemName);
                }
            }
            if (items.length) sections.push(section(id, list(items)));
            end = sections.length;
        } else if (id === Section.alias && omittedIndex >= 0) {
            let [count, position] = readNumber(bytes, start);
            for (; count > 0; count--) {
                const sort = bytes[position];
                if (sort === 0 || bytes[position + 1] !== 0) break;
                let instance;
                [instance, position] = readNumber(bytes, position + 2);
                const nameStart = position;
                [, position] = readName(position);
                if (instance === omittedIndex) break;
                items.push(Buffer.concat([Buffer.from([sort, 0]), number(instance > omittedIndex ? instance - 1 : instance), bytes.subarray(nameStart, position)]));
            }
            // Others are only after the imports, with the parts that are not copied.
            if (count > 0) break;
            sections.push(section(id, list(items)));
        } else if (id === Section.type || id === Section.alias) {
            sections.push(bytes.subarray(at, next));
        } else if (id !== 0) {
            break;
        }
        at = next;
    }
    if (omitted && omittedIndex < 0) throw new Error(`There is no import ${omitted}`);
    return { sections: sections.slice(0, end), instances };
}

const client = readFileSync(clientPath);
const peer = readFileSync(peerPath);
const { sections, instances } = readImports(client, interfaceName);
const argument = (itemName, index) => Buffer.concat([name(itemName), Buffer.from([SortInstance]), number(index)]);
const pass = names => names.map(itemName => {
    const index = instances.indexOf(itemName);
    if (index < 0) throw new Error(`The client does not import ${itemName}, which the peer needs`);
    return argument(itemName, index);
});
const instantiate = (component, items) => section(Section.instance, list([Buffer.concat([Buffer.from([0]), number(component), list(items)])]));
const aliasExport = (instance, itemName) => section(Section.alias, list([Buffer.concat([Buffer.from([SortInstance, 0]), number(instance), name(itemName)])]));
const run = "wasi:cli/run@0.3.0";
// The instances after the imports, in this order: the peer, its interface, the client and its "run".
const first = instances.length;
writeFileSync(outputPath, Buffer.concat([
    client.subarray(0, 8),
    ...sections,
    section(Section.component, peer),
    section(Section.component, client),
    instantiate(0, pass(readImports(peer).instances)),
    aliasExport(first, interfaceName),
    instantiate(1, [...pass(instances), argument(interfaceName, first + 1)]),
    aliasExport(first + 2, run),
    section(Section.export, list([Buffer.concat([Buffer.from([0]), name(run), Buffer.from([SortInstance]), number(first + 3), Buffer.from([0])])])),
]));
