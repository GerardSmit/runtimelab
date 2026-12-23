// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using Xunit;

namespace System.Security.Cryptography
{
    // The upstream tests are skipped on browser-wasm, which has no AES upstream. Their namespaces find this attribute before
    // the one of xunit, so that they run here without a change.
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
    internal sealed class SkipOnPlatformAttribute : Attribute
    {
        public SkipOnPlatformAttribute(TestPlatforms testPlatforms, string reason)
        {
        }
    }
}
