// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using Microsoft.Extensions.Configuration;

// The host passes "Key" and "Section__Name" with -S config-var.
IConfiguration configuration = new ConfigurationBuilder().AddWasiConfig().Build();

bool passed = configuration["Key"] == "Value"
    && configuration["key"] == "Value"
    && configuration.GetSection("Section")["Name"] == "a b=c"
    && configuration["Missing"] is null;

Console.WriteLine(passed ? "PASSED" : $"FAILED: Key='{configuration["Key"]}', Section:Name='{configuration["Section:Name"]}'");
return passed ? 100 : 1;
