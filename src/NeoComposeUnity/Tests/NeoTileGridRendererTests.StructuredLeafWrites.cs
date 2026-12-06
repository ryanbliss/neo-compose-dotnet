// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// A NeoScript field write (<c>obj.Position.x = 3</c>) stores its row as a
    /// leaf write unless a placement could read it. Those keep the plan, which
    /// validates and indexes the move.
    /// </summary>
    public partial class NeoTileGridRendererTests
    {
        [Test]
        public void PlacedObjectPositionFieldWriteKeepsThePlan()
        {
            var data = BuildClassBackedTileGridProjectData();
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            NeoTileGridPrimitive.ResolveForSave(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            string positionId = ((ObjectMemberValue)client.ResolveValueRow("shop-1")!).value!["Position"];
            var moved = (Vector3MemberValue)client.CloneRowForWrite(client.ResolveValueRow(positionId)!);
            moved.value = new NeoVector3Value { x = 99, y = 99, z = 0 };
            long revision = client.WriteRevision;

            Assert.IsFalse(client.TryWriteStructuredLeaf(NeoValueOwnership.Save, moved));

            Assert.AreEqual(revision, client.WriteRevision);
        }
    }
}
