// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

using NeoCompose.Runtime;
using NUnit.Framework;

/// <summary>
/// Makes every replay in this assembly's tests also do the work its
/// shortcuts skip, so a shortcut that would change a result fails the test
/// that reaches it.
/// </summary>
[SetUpFixture]
public sealed class VerifyReplayShortcutsDuringTests
{
    [OneTimeSetUp]
    public void Verify() => NeoClient.VerifiesReplayShortcuts = true;

    [OneTimeTearDown]
    public void Restore() => NeoClient.VerifiesReplayShortcuts = false;
}
