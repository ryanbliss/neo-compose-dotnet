// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

using NeoCompose.Runtime;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// Tests in this namespace run the placement walk even when a replay
    /// could skip it, so a replayed row the walk would change fails the
    /// test that reaches it. A second global setup fixture beside
    /// <see cref="MuteAudioDuringTests"/> did not run, so this one sits in
    /// <c>NeoCompose.Tests</c>, which holds every package test.
    /// </summary>
    [SetUpFixture]
    public sealed class VerifyReplayShortcutsDuringTests
    {
        [OneTimeSetUp]
        public void Verify() => NeoClient.VerifiesReplayShortcuts = true;

        [OneTimeTearDown]
        public void Restore() => NeoClient.VerifiesReplayShortcuts = false;
    }
}
