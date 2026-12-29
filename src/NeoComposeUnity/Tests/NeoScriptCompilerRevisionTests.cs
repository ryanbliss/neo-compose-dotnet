// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// The compiler-revision handshake. A deployment recompiles its whole
    /// fleet on every revision bump, so this SDK executes exactly
    /// <see cref="FunctionWithReturnType.CurrentCompilerRevision"/>: an older
    /// stamp, a newer stamp and an absent stamp are all rejected before any
    /// instruction runs. The fixture sweep keeps the vendored corpora on that
    /// same revision so a bump cannot leave a test body behind.
    /// </summary>
    public class NeoScriptCompilerRevisionTests
    {
        private const string PackageRoot =
            "Packages/com.ryanbliss.neocompose/Tests";

        // ------------------------------------------------------------------
        // Execution gate.
        // ------------------------------------------------------------------

        [Test]
        public void CurrentRevision_Executes()
        {
            Assert.AreEqual(
                7d,
                Evaluate(Body(FunctionWithReturnType.CurrentCompilerRevision)));
        }

        [Test]
        public void MissingStamp_IsRejectedWithAPullAndExportInstruction()
        {
            NeoScriptPreExecutionValidationError error =
                Assert.Throws<NeoScriptPreExecutionValidationError>(
                    () => Evaluate(Body(null)))!;

            Assert.AreEqual(
                "NeoScript body carries no compiler revision stamp; this SDK "
                    + "executes only revision "
                    + FunctionWithReturnType.CurrentCompilerRevision
                    + ". Run `neo pull` and `neo export` against a Neo Compose "
                    + "deployment at revision "
                    + FunctionWithReturnType.CurrentCompilerRevision
                    + ".",
                error.Message);
        }

        [Test]
        public void PriorRevision_IsRejected()
        {
            AssertStampRejected(
                FunctionWithReturnType.CurrentCompilerRevision - 1);
        }

        [Test]
        public void FutureRevision_IsRejected()
        {
            AssertStampRejected(
                FunctionWithReturnType.CurrentCompilerRevision + 1);
        }

        private static void AssertStampRejected(int stamp)
        {
            NeoScriptPreExecutionValidationError error =
                Assert.Throws<NeoScriptPreExecutionValidationError>(
                    () => Evaluate(Body(stamp)))!;

            Assert.AreEqual(
                "NeoScript body is stamped compiler revision "
                    + stamp
                    + "; this SDK executes only revision "
                    + FunctionWithReturnType.CurrentCompilerRevision
                    + ". Run `neo pull` and `neo export` against a deployment at revision "
                    + FunctionWithReturnType.CurrentCompilerRevision
                    + ", or install the SDK release that matches the export.",
                error.Message);
        }

        // ------------------------------------------------------------------
        // Fixture sweep. Every compiled body the test assembly can load must
        // already be on the revision the runtime accepts, or the fixture is
        // dead weight that no test can execute.
        // ------------------------------------------------------------------

        [Test]
        public void EveryLoadableFixtureIsStampedAtTheCurrentRevision()
        {
            var stale = new List<string>();
            var swept = new List<string>();

            string[] fixtureFiles = Directory.GetFiles(PackageRoot, "*.json");
            Assert.IsNotEmpty(
                fixtureFiles,
                $"No JSON fixtures were enumerable under '{PackageRoot}'.");
            foreach (string path in fixtureFiles)
            {
                CollectStale(
                    Path.GetFileName(path),
                    File.ReadAllText(path),
                    swept,
                    stale);
            }

            CollectStale(
                nameof(NeoConstructorParityFixture),
                NeoConstructorParityFixture.Json,
                swept,
                stale);
            CollectStale(
                nameof(NeoScriptControlFlowParityFixture),
                NeoScriptControlFlowParityFixture.Json,
                swept,
                stale);

            string helloWorldProjectJson = File.ReadAllText("Assets/Resources/Neo/project.json");
            CollectStale(
                "HelloWorld offline project.json",
                helloWorldProjectJson,
                swept,
                stale);
            foreach (string file in NeoValuePartitions.ReadIndexFiles(helloWorldProjectJson))
            {
                CollectStale(
                    $"HelloWorld offline {file}",
                    File.ReadAllText(Path.Combine("Assets/Resources/Neo", file)),
                    swept,
                    stale);
            }

            CollectionAssert.IsEmpty(
                stale,
                "Re-stamp these bodies at revision "
                    + FunctionWithReturnType.CurrentCompilerRevision
                    + "; the runtime executes nothing else. Swept: "
                    + string.Join(", ", swept));
        }

        [Test]
        public void TheSweepReadsPastCommentsAndRefusesATruncatedDocument()
        {
            const string body = "{\"parameters\":/*x*/[],\"instructions\":[],\"compilerRevision\":/*x*/-1";
            var stale = new List<string>();
            CollectStale("commented", body + "}", new List<string>(), stale);
            Assert.That(stale, Has.Count.EqualTo(1));
            Assert.Throws<JsonReaderException>(() => CollectStale("truncated", body, new List<string>(), stale));
        }

        private static void CollectStale(
            string label,
            string json,
            List<string> swept,
            List<string> stale)
        {
            int bodies = 0;
            foreach ((string bodyPath, object? stamp) in CompiledBodies(json))
            {
                bodies++;
                if (stamp is long revision && revision == FunctionWithReturnType.CurrentCompilerRevision)
                    continue;
                stale.Add($"{label}: {bodyPath} = {stamp ?? "absent"}");
            }
            swept.Add($"{label} ({bodies} bodies)");
        }

        /// <summary>
        /// The path and <c>compilerRevision</c> of every compiled-body-shaped
        /// object in the document: the wire shape carries a parameter list and
        /// an instruction list. Streams, because the fixtures total tens of
        /// megabytes and building their trees is all this sweep would do.
        /// </summary>
        private static IEnumerable<(string path, object? stamp)> CompiledBodies(string json)
        {
            var open = new Stack<(bool parameters, bool instructions, object? stamp)>();
            using JsonTextReader reader = NeoTestExport.Reader(json);
            string? property = null;
            while (reader.Read())
            {
                if (reader.TokenType == JsonToken.Comment)
                    continue;
                if (reader.TokenType == JsonToken.PropertyName)
                {
                    property = (string)reader.Value!;
                    continue;
                }
                if (property is "parameters" or "instructions" && reader.TokenType == JsonToken.StartArray)
                {
                    var body = open.Pop();
                    open.Push((body.parameters || property == "parameters", body.instructions || property == "instructions", body.stamp));
                }
                else if (property == "compilerRevision")
                {
                    var body = open.Pop();
                    open.Push((body.parameters, body.instructions, reader.Value));
                }
                property = null;
                if (reader.TokenType == JsonToken.StartObject)
                    open.Push(default);
                else if (reader.TokenType == JsonToken.EndObject && open.Pop() is { parameters: true, instructions: true } closed)
                    yield return (reader.Path, closed.stamp);
            }
            if (open.Count != 0)
                throw new JsonReaderException("The document ends inside an object.");
        }

        // ------------------------------------------------------------------
        // Fixture.
        // ------------------------------------------------------------------

        private static object? Evaluate(FunctionWithReturnType body) =>
            NSGetterEvaluator.Evaluate(
                body,
                new NSGetterEvaluator.Context(
                    NeoTestSaveStack.LoadClient(
                        File.ReadAllText(
                            Path.Combine(PackageRoot, "synth-example.json"))),
                    thisValue: null,
                    rootValue: null));

        /// <summary>A getter that returns 7 under the supplied stamp.</summary>
        private static FunctionWithReturnType Body(int? compilerRevision)
        {
            var intType = new PrimitiveTypeInfo
            {
                type = MemberKind.Int,
                required = true,
            };
            return new FunctionWithReturnType
            {
                compilerRevision = compilerRevision,
                parameters = System.Array.Empty<Variable>(),
                typeInfo = intType,
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = new ValuePointer
                        {
                            type = PointerKind.Value,
                            value = new Value
                            {
                                typeInfo = intType,
                                value = JToken.FromObject(7),
                            },
                        },
                    },
                },
            };
        }
    }
}
