// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The body of the "/compute" request: a JSON array of 105 items (about 10 KB). The Worker uses it to warm the route up
// in the global scope, and "run-bench.mjs" sends it.
export function computeBody() {
    const tags = ["alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta", "iota", "kappa", "lambda", "mu", "nu", "xi", "omicron"];
    const items = [];
    for (let i = 0; i < 105; i++) {
        items.push({
            id: i,
            tag: tags[(i * 7) % tags.length],
            name: `item-${i}-${"abcdefghij".repeat(1 + (i % 4))} with a longer description that makes the body larger, number ${i * 31 % 97}`,
            price: Math.round((1 + (i * 37) % 500) * 7.5) / 10,
            quantity: 1 + (i * 13) % 9,
        });
    }
    return JSON.stringify(items);
}
