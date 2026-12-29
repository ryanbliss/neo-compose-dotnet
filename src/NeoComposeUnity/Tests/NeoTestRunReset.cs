// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using NeoCompose.Runtime;
using NeoCompose.Tests;
using NUnit.Framework.Interfaces;
using UnityEngine.TestRunner;

[assembly: TestRunCallback(typeof(NeoTestRunReset))]

namespace NeoCompose.Tests
{
    /// <summary>
    /// Run-wide state each test or fixture starts without. Unity allows one
    /// run callback per assembly, and run callbacks fire for every test in the
    /// run.
    /// </summary>
    public sealed class NeoTestRunReset : ITestRunCallback
    {
        public void RunStarted(ITest testsToRun)
        {
        }

        public void RunFinished(ITestResult testResults)
        {
        }

        /// <summary>
        /// Each test starts with no current store, as a play session does
        /// (P104 §4.1). Most tests never dispose their stores, so the first
        /// would otherwise own the user file for every later test, including
        /// the sample's.
        /// </summary>
        public void TestStarted(ITest test)
        {
            if (!test.IsSuite)
                NeoProjectStore.ResetCurrent();
        }

        /// <summary>
        /// A parameterized group drops the exports its clients shared, and a
        /// fixture also the files it parsed. Unity's collector scans the whole
        /// live heap, so exports kept for the run slow every later
        /// allocation-heavy test.
        /// </summary>
        public void TestFinished(ITestResult result)
        {
            if (!result.Test.IsSuite)
                return;
            if (result.Test.Method is null)
                NeoTestExport.ReleaseParsed();
            else
                NeoTestExport.ReleaseShared();
        }
    }
}
