// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Text;
using Microsoft.Extensions.Caching.Distributed;

using var cache = new WasiKeyValueCache();

await cache.SetStringAsync("key", "value");
Check(await cache.GetStringAsync("key") == "value", "the stored value");
cache.Set("empty", Array.Empty<byte>(), new DistributedCacheEntryOptions());
Check(cache.Get("empty") is { Length: 0 }, "an empty value");
await cache.RemoveAsync("key");
Check(cache.Get("key") is null, "a removed value");

bool rejected = false;
try
{
    cache.Set("key", Encoding.UTF8.GetBytes("value"), new DistributedCacheEntryOptions { SlidingExpiration = TimeSpan.FromMinutes(1) });
}
catch (NotSupportedException)
{
    rejected = true;
}
Check(rejected, "expiration options are rejected");

Console.WriteLine("PASSED");
return 100;

static void Check(bool condition, string what)
{
    if (!condition)
    {
        Console.WriteLine($"FAILED: {what}");
        Environment.Exit(1);
    }
}
