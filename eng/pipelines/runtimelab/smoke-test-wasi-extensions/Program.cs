// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.InteropServices.Wasi;
#if PART_KEYVALUE || PART_UNSUPPORTED
using System.Text;
using Microsoft.Extensions.Caching.Distributed;
#endif
#if PART_CONFIG || PART_UNSUPPORTED
using Microsoft.Extensions.Configuration;
#endif

bool passed = true;

#if PART_CONFIG
// The host passes "Key" and "Section__Name" with -S config-var.
IConfiguration configuration = new ConfigurationBuilder().AddWasiConfig().Build();

passed = configuration["Key"] == "Value"
    && configuration["key"] == "Value"
    && configuration.GetSection("Section")["Name"] == "a b=c"
    && configuration["Missing"] is null;
#elif PART_KEYVALUE
using var cache = new WasiKeyValueCache();

await cache.SetStringAsync("key", "value");
passed = await cache.GetStringAsync("key") == "value";
cache.Set("empty", Array.Empty<byte>(), new DistributedCacheEntryOptions());
passed &= cache.Get("empty") is { Length: 0 };
await cache.RemoveAsync("key");
passed &= cache.Get("key") is null;

try
{
    cache.Set("key", Encoding.UTF8.GetBytes("value"), new DistributedCacheEntryOptions { SlidingExpiration = TimeSpan.FromMinutes(1) });
    passed = false;
}
catch (NotSupportedException)
{
}
#elif PART_WIT
// Bindings that the source generator writes for the files in "wit".
passed = Wasi.Random.Random.GetRandomBytes(5).Length == 5
    && Wasi.Random.Random.GetRandomU64() != Wasi.Random.Random.GetRandomU64()
    && Array.Exists(Wasi.Cli.Environment.GetEnvironment(), item => item == ("KEY", "a value"));
#elif PART_UNSUPPORTED
passed = Throws(() => new ConfigurationBuilder().AddWasiConfig().Build()) && Throws(() => new WasiKeyValueCache());
#endif

// This application is not for WASI preview 3.
passed &= Throws(() => WasiAsync.FromSubtask(0));

Console.WriteLine(passed ? "PASSED" : "FAILED");
return passed ? 100 : 1;

static bool Throws(Action action)
{
    try
    {
        action();
        return false;
    }
    catch (PlatformNotSupportedException)
    {
        return true;
    }
}
