// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma once

// Counts the threads that wait for a collection to end, so that an explicit collection can let them continue first.
//
// Such a thread checks for the next collection once it wakes up. If one started by then, it waits again. With a thread
// that collects in a loop, the time between two collections is shorter than the time it takes to wake up.
class CollectionWaiters
{
public:
    static void Enter();
    static void Leave();

    // Waits until no thread is left that waits for an earlier collection, for a limited time.
    // Must be called in preemptive mode.
    static void LetRun();
};
