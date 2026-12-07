// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.IO;
using System.Linq;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// Verifies unstored getter results against `neo test`: a field that holds
    /// another getter's result, and a result's list passed as an argument.
    /// </summary>
    public class UnstoredResultFieldTests
    {
        private const string PackageRoot = "Packages/com.ryanbliss.neocompose/Tests";

        [TestCase("ListParameter")]
        [TestCase("LocalListParameter")]
        [TestCase("GetterResultField")]
        [TestCase("SelfTypedGetterResultField")]
        [TestCase("GetterResultFieldAfterChange")]
        [TestCase("GetterResultInLocalField")]
        public void MatchesCli(string probe)
        {
            using NeoClient client = Client();
            Assert.AreEqual(true, Invoke(client, probe), probe);
        }

        // NeighborEvaluation builds a cell pattern after it stores Needs in its
        // result, so the pattern becomes temporary rows that its own read reclaims.
        [TestCase("Evaluation", "EvaluationTotal", 10)]
        [TestCase("NeighborEvaluation", "NeighborTotal", 10)]
        public void WatchedGetterHoldingAnotherGettersResultSettles(string getter, string total, int changedTotal)
        {
            using NeoClient client = Client();
            // Unloads has OnUnload, so the rows a commit removes stay departed
            // until the drain ends.
            client.StartScriptRuntime();
            Invoke(client, total);
            var node = NeoGeneratedTypesSupport.StaticBinding(client, Member(client, "P").id, NeoValueOwnership.Session)
                .GetRequiredNode<NeoMemberClassWritable>();
            using var view = new WatchView(client, node, client.classes.Values.Single(type => type.name == "Plant").id);
            int prepares = 0;
            node.PrepareChanged += _ =>
            {
                if (++prepares > 20)
                    throw new InvalidOperationException("The watched getter kept changing.");
            };
            int heard = 0;
            using IDisposable watch = view.Watch(getter, () => heard++);

            Assert.AreEqual(2.0, Invoke(client, "Bump"));

            Assert.AreEqual(1, heard);
            Assert.AreEqual((double)changedTotal, Invoke(client, total));
        }

        private static NeoClient Client()
        {
            ProjectData data = NeoTestExport.Read(File.ReadAllText(PackageRoot + "/unstored-result-fields-export.json"));
            return NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false);
        }

        private static Member Member(NeoClient client, string name) =>
            client.members.Values.Single(member => member.name == name);

        private static object? Invoke(NeoClient client, string probe) =>
            NeoMemberNSFunction.GetOrCreateStatic(client, Member(client, probe).id).InvokeStatic(Array.Empty<object?>());

        private sealed class WatchView : NeoGeneratedClassValue
        {
            internal WatchView(NeoClient client, NeoMemberClass node, string classId)
                : base(client, node, classId, false, node.ownership)
            {
            }

            internal IDisposable Watch(string key, Action handler) =>
                WatchField(new NeoField<object?>(key), (_, _) => handler(), () => ComputeProperty(key).value);
        }
    }
}
