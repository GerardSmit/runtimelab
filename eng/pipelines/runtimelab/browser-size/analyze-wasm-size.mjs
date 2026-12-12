// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Breaks a linked "dotnet.native.wasm" down by where its bytes come from, from the module itself and the
// map the linker writes with "IlcGenerateMstatFile" (wasm-ld "--Map"):
// - the module's sections (code, data, names, custom sections);
// - code per input library, and the managed code per assembly and namespace (from the ILC symbol names);
// - data per input library, and the data ILC emits per kind (type structures, reflection metadata, stack
//   trace data, frozen objects, ...);
// and records the raw and brotli size of each part, plus of the files a browser downloads.
//
// Usage: node analyze-wasm-size.mjs --wasm <file> --linkmap <file> --publish <dir> [--app a] [--variant v]
//        [--out size.json] [--top 40]
// The brotli size of a part is that of its bytes compressed on their own, so the parts do not add up to the
// brotli size of the module exactly.

import { readFileSync, writeFileSync, readdirSync, statSync, existsSync } from 'node:fs'
import { join, basename, dirname } from 'node:path'
import { brotliCompressSync, constants } from 'node:zlib'

const args = Object.fromEntries(process.argv.slice(2).reduce((acc, arg, i, all) => {
    if (arg.startsWith('--')) acc.push([arg.slice(2), all[i + 1]]);
    return acc;
}, []));
const top = Number(args.top ?? 40);

const brotli = buf => buf.length === 0 ? 0 : brotliCompressSync(buf, {
    params: { [constants.BROTLI_PARAM_QUALITY]: 11, [constants.BROTLI_PARAM_SIZE_HINT]: buf.length }
}).length;

// ---- The module ----

function readModule(bytes) {
    let pos = 8;
    const u32 = () => {
        let result = 0, shift = 0, b;
        do { b = bytes[pos++]; result |= (b & 0x7f) << shift; shift += 7; } while (b & 0x80);
        return result >>> 0;
    };
    const name = () => { const len = u32(); const s = bytes.subarray(pos, pos + len).toString('utf8'); pos += len; return s; };
    const sections = [], functions = [], data = [];
    let importedFunctions = 0;
    while (pos < bytes.length) {
        const id = bytes[pos++];
        const size = u32();
        const start = pos, end = pos + size;
        let sectionName = ['custom', 'type', 'import', 'function', 'table', 'memory', 'global', 'export', 'start', 'element', 'code', 'data', 'datacount', 'tag'][id] ?? `id${id}`;
        if (id === 0) sectionName = `custom:${name()}`;
        if (id === 2) {
            for (let n = u32(), i = 0; i < n; i++) {
                name(); name();
                const kind = bytes[pos++];
                if (kind === 0) { u32(); importedFunctions++; }
                else if (kind === 1) { pos++; const flags = u32(); u32(); if (flags & 1) u32(); }
                else if (kind === 2) { const flags = u32(); u32(); if (flags & 1) u32(); }
                else if (kind === 3) { pos++; pos++; }
                else if (kind === 4) { pos++; u32(); }
            }
        }
        if (id === 10) {
            for (let n = u32(), i = 0; i < n; i++) {
                const bodyStart = pos;
                const len = u32();
                functions.push({ start: bodyStart, end: pos + len });
                pos += len;
            }
        }
        if (id === 11) {
            for (let n = u32(), i = 0; i < n; i++) {
                const flags = u32();
                let address = null;
                if (flags === 0 || flags === 2) {
                    if (flags === 2) u32();
                    // A constant expression: i32.const <address> end (or a global.get for relocatable code).
                    const op = bytes[pos++];
                    if (op === 0x41) {
                        let result = 0, shift = 0, b;
                        do { b = bytes[pos++]; result |= (b & 0x7f) << shift; shift += 7; } while (b & 0x80);
                        address = result >>> 0;
                    } else { u32(); }
                    pos++;
                }
                const len = u32();
                data.push({ address, start: pos, end: pos + len });
                pos += len;
            }
        }
        sections.push({ name: sectionName, size: end - start, start, end });
        pos = end;
    }
    return { sections, functions, data, importedFunctions };
}

// ---- The linker map ----
// Lines are "<addr> <offset> <size> <name>", where the name is an output section (no indentation), an
// output data segment (no indentation, inside DATA), an input chunk ("file:(symbol)", 8 spaces) or a
// symbol (16 spaces).

function readLinkMap(path) {
    const chunks = [];
    let section = null, segment = null;
    for (const line of readFileSync(path, 'utf8').split(/\r?\n/).slice(1)) {
        const m = /^\s*(\S+)\s+([0-9a-f]+)\s+([0-9a-f]+) (\s*)(.*)$/.exec(line);
        if (!m) continue;
        const [, addr, , size, indent, text] = m;
        if (indent.length === 0) {
            if (text.startsWith('.')) segment = text; else { section = text; segment = null; }
            continue;
        }
        if (indent.length !== 8) continue;
        const paren = text.lastIndexOf(':(');
        chunks.push({
            section, segment,
            address: addr === '-' ? null : parseInt(addr, 16),
            size: parseInt(size, 16),
            file: paren >= 0 ? text.slice(0, paren) : text,
            symbol: paren >= 0 ? text.slice(paren + 2, -1) : '',
        });
    }
    return chunks;
}

// ---- Classification ----

const ilcObject = file => /[\\/]native[\\/][^\\/]+\.(\d+\.)?o$/.test(file) && !/packages[\\/]/.test(file);

function libraryOf(file) {
    if (file === '<internal>') return 'linker';
    if (ilcObject(file)) return 'managed (ILC)';
    let name = file.replace(/\(.*$/, '');
    name = name.split(/[\\/]/).pop();
    return name.replace(/\.(a|o)$/, '');
}

// The ILC names of an assembly: "System.Private.CoreLib" is "S_P_CoreLib", "System.Private.X" is "S_P_X".
function mangleAssembly(name) {
    return name.replace(/^System\.Private\./, 'S_P_').replace(/[^A-Za-z0-9]/g, '_');
}

function assemblyNamesFromIlcRsp(linkmap) {
    const names = new Set(['System.Private.CoreLib']);
    const dir = dirname(linkmap);
    for (const file of readdirSync(dir).filter(f => f.endsWith('.ilc.rsp'))) {
        for (const line of readFileSync(join(dir, file), 'utf8').split(/\r?\n/)) {
            const m = /^(?:-r:)?(.+\.dll)$/.exec(line.trim());
            if (m) names.add(basename(m[1].replace(/"/g, ''), '.dll'));
        }
    }
    return [...names].map(n => ({ name: n, prefix: mangleAssembly(n) + '_' })).sort((a, b) => b.prefix.length - a.prefix.length);
}

function managedOwner(symbol, assemblies) {
    // Data symbols carry a kind prefix, e.g. "__MethodTable_", "__GCStaticBase_", "__writableData".
    let name = symbol.replace(/^\.(rodata|data|bss|tdata)\./, '').replace(/^__(MethodTable|GenericDict|ehinfo|NonGCStaticBase|GCStaticBase|ThreadStaticsIndex|ThreadStaticBase|writableData|fieldrvadata)_?/, '');
    if (name.startsWith('Internal_CompilerGenerated')) return { assembly: '(compiler generated)', namespace: '' };
    for (const { name: assembly, prefix } of assemblies) {
        if (name.startsWith(prefix)) {
            // "<Namespace>_<Type>__<Method>": namespaces and types are both joined with "_", so the namespace is
            // taken as the part before the last segment of the type name.
            const typeName = name.slice(prefix.length).split('__')[0].replace(/<.*$/, '');
            const parts = typeName.split('_').filter(Boolean);
            const namespace = parts.length > 1 ? parts.slice(0, -1).join('.') : '';
            return { assembly, namespace };
        }
    }
    return { assembly: '(other)', namespace: '' };
}

function ilcDataKind(symbol) {
    const name = symbol.replace(/^\.(rodata|data|bss|tdata)\./, '');
    if (name === '__embedded_metadata') return 'reflection metadata';
    if (name.startsWith('_stacktrace')) return 'stack trace data';
    if (name === '__FrozenSegmentStart') return 'frozen objects (strings, preinitialized statics)';
    if (name.includes('_PrivateImplementationDetails_')) return 'static data blobs (RVA fields)';
    if (name.startsWith('__MethodTable_')) return 'type structures (MethodTables)';
    if (name.startsWith('__GenericDict_')) return 'generic dictionaries';
    if (name.startsWith('__ehinfo_')) return 'exception handling info';
    if (/^__(NonGCStaticBase|GCStaticBase|ThreadStatic|writableData|GCStaticRegion)/.test(name) || name.includes('PreInitData')) return 'statics';
    if (/hashtable|Hashtable|_map$|_map_|__unboxing|_stub_targets|__array_type_map/.test(name)) return 'runtime and reflection maps';
    if (/^__external_|Fixups|_references$/.test(name)) return 'indirection tables';
    if (name.startsWith('__InterfaceDispatch')) return 'interface dispatch cells';
    if (name.startsWith('__embedded_resource')) return 'embedded resources';
    if (name.startsWith('g_compilerEmbedded')) return 'runtime config knobs';
    return 'other ILC data';
}

// ---- Analysis ----

const bytes = readFileSync(args.wasm);
const module = readModule(bytes);
// Without a map (an application of another runtime), only the module's sections and the files are measured.
const chunks = args.linkmap ? readLinkMap(args.linkmap) : [];
const assemblies = args.linkmap ? assemblyNamesFromIlcRsp(args.linkmap) : [];

const add = (table, key, size, part) => {
    const entry = table[key] ??= { raw: 0, parts: [] };
    entry.raw += size;
    if (part) entry.parts.push(part);
};

// Code: the functions of the map, in order, match the bodies of the code section when the linker's output
// was not rewritten afterwards; otherwise only the sizes in the map are used.
const codeChunks = chunks.filter(c => c.section === 'CODE');
const sameFunctions = codeChunks.length > 0 && codeChunks.length === module.functions.length;
const codeByLibrary = {}, codeByAssembly = {}, codeByNamespace = {};
codeChunks.forEach((chunk, i) => {
    const body = sameFunctions ? bytes.subarray(module.functions[i].start, module.functions[i].end) : null;
    const size = body ? body.length : chunk.size;
    let library = libraryOf(chunk.file);
    if (library === 'libPortableRuntime' && /^_ZN(3WKS|3SVR|6GCHeap|7gc_heap|8GCConfig|10GCToEEInterface|12GCHandleManager|16GCHandleStore|6Ref_)/.test(chunk.symbol)) library = 'libPortableRuntime (GC)';
    add(codeByLibrary, library, size, body);
    if (library === 'managed (ILC)') {
        const { assembly, namespace } = managedOwner(chunk.symbol, assemblies);
        add(codeByAssembly, assembly, size, body);
        add(codeByNamespace, `${assembly}: ${namespace || '(no namespace)'}`, size, body);
    }
});

// Data: taken from the data segments of the module by address, so the brotli sizes are of the real bytes.
const dataAt = (address, size) => {
    for (const seg of module.data) {
        if (seg.address !== null && address >= seg.address && address + size <= seg.address + (seg.end - seg.start)) {
            return bytes.subarray(seg.start + address - seg.address, seg.start + address - seg.address + size);
        }
    }
    return null;
};
const dataByLibrary = {}, ilcDataByKind = {}, ilcTypesByAssembly = {};
let bssSize = 0;
for (const chunk of chunks.filter(c => c.section === 'DATA')) {
    if (chunk.segment === '.bss' || chunk.symbol.startsWith('.bss')) { bssSize += chunk.size; continue; }
    const content = chunk.address !== null ? dataAt(chunk.address, chunk.size) : null;
    const library = libraryOf(chunk.file);
    add(dataByLibrary, library, chunk.size, content);
    if (library === 'managed (ILC)') {
        const kind = ilcDataKind(chunk.symbol);
        add(ilcDataByKind, kind, chunk.size, content);
        if (kind.startsWith('type structures') || kind === 'generic dictionaries' || kind === 'statics' || kind === 'exception handling info') {
            add(ilcTypesByAssembly, managedOwner(chunk.symbol, assemblies).assembly, chunk.size, content);
        }
    }
}

const finish = (table, limit = Infinity) => Object.entries(table)
    .sort((a, b) => b[1].raw - a[1].raw)
    .slice(0, limit)
    .map(([name, { raw, parts }]) => ({ name, raw, brotli: parts.length ? brotli(Buffer.concat(parts)) : null }));

// Files a browser downloads: the application's files, without the debug info and precompressed copies.
function downloadFiles(dir) {
    const files = [];
    const walk = d => {
        for (const entry of readdirSync(d)) {
            const path = join(d, entry);
            if (statSync(path).isDirectory()) { walk(path); continue; }
            if (/\.(br|gz|debug\.wasm|map|pdb|json|d\.ts|mjs\.map)$/.test(entry) && !/\.boot\.json$/.test(entry)) continue;
            if (/^(run-in-|measure-)/.test(entry)) continue;
            // The loader picks one ICU shard from the browser's language; the English one is counted.
            if (/^icudt_(?!EFIGS)/.test(entry)) continue;
            if (/\.(dll|wasm|js|mjs|dat|webcil|html|css|ico|png)$/.test(entry) || /blazor\.boot\.json$/.test(entry)) files.push(path);
        }
    };
    const root = existsSync(join(dir, 'wwwroot')) ? join(dir, 'wwwroot') : dir;
    walk(root);
    return files.map(path => {
        // The published module counts as the analyzed one, which a lever may have post-processed (wasm-opt).
        const content = /^dotnet\.native(\.[a-z0-9]+)?\.wasm$/.test(basename(path)) ? bytes : readFileSync(path);
        return { name: path.slice(root.length + 1).replace(/\\/g, '/'), raw: content.length, brotli: brotli(content) };
    }).sort((a, b) => b.raw - a.raw);
}

const files = args.publish ? downloadFiles(args.publish) : [];
const result = {
    app: args.app ?? '', variant: args.variant ?? '',
    wasm: { raw: bytes.length, brotli: brotli(bytes) },
    download: { raw: files.reduce((s, f) => s + f.raw, 0), brotli: files.reduce((s, f) => s + f.brotli, 0) },
    files,
    sections: module.sections.map(s => ({ name: s.name, raw: s.size, brotli: brotli(bytes.subarray(s.start, s.end)) })).sort((a, b) => b.raw - a.raw),
    functionsMatchMap: sameFunctions,
    bss: bssSize,
    codeByLibrary: finish(codeByLibrary),
    codeByAssembly: finish(codeByAssembly),
    codeByNamespace: finish(codeByNamespace, top),
    dataByLibrary: finish(dataByLibrary),
    ilcDataByKind: finish(ilcDataByKind),
    ilcTypeDataByAssembly: finish(ilcTypesByAssembly, top),
};

if (args.out) writeFileSync(args.out, JSON.stringify(result, null, 2));

const kb = n => n === null ? '' : (n / 1024).toFixed(1).padStart(9);
const print = (title, rows) => {
    console.log(`\n${title}\n${'KiB'.padStart(9)} ${'br KiB'.padStart(9)}  name`);
    for (const r of rows) console.log(`${kb(r.raw)} ${kb(r.brotli)}  ${r.name}`);
};
console.log(`${result.app} ${result.variant}: dotnet.native.wasm ${kb(result.wasm.raw)} KiB, brotli ${kb(result.wasm.brotli)} KiB; download ${kb(result.download.raw)} KiB, brotli ${kb(result.download.brotli)} KiB`);
print('Files', files);
print('Sections', result.sections);
print(`Code by library${sameFunctions ? '' : ' (sizes from the map; the module was rewritten after linking)'}`, result.codeByLibrary);
print('Managed code by assembly', result.codeByAssembly);
print(`Managed code by namespace (top ${top})`, result.codeByNamespace);
print('Data by library', result.dataByLibrary);
print('ILC data by kind', result.ilcDataByKind);
print(`Type structures, dictionaries, statics and EH info by assembly (top ${top})`, result.ilcTypeDataByAssembly);
