// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

using NeoCompose.Runtime;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// Makes every replay in this namespace's tests also walk the rows its
    /// placement leaves as the replay placed them, so a row that would
    /// change fails the test that reaches it. Unity runs one setup fixture per namespace, and
    /// <see cref="MuteAudioDuringTests"/> is the global one.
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
