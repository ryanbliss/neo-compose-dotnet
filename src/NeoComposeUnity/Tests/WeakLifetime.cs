// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable
using System;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace NeoCompose.Tests
{
    internal static class WeakLifetime
    {
        // Mono's conservative GC can retain dead locals on an active stack.
        // A joined thread leaves only the weak reference for the assertion.
        internal static WeakReference OnTemporaryStack(Func<WeakReference> create)
        {
            WeakReference? reference = null;
            ExceptionDispatchInfo? failure = null;
            var worker = new Thread(() =>
            {
                try
                {
                    reference = create();
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                }
            });
            worker.Start();
            worker.Join();
            failure?.Throw();
            return reference!;
        }
    }
}
