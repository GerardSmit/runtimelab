// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
#if !PART_NONE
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
#elif PART_UNSUPPORTED
passed = Throws(() => new ConfigurationBuilder().AddWasiConfig().Build());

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
#endif

Console.WriteLine(passed ? "PASSED" : "FAILED");
return passed ? 100 : 1;
