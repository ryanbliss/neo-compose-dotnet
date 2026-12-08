// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.Text;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// T884. The dialogue variable token: how a stored line's
    /// <c>{{neo-var:id}}</c> tokens read. Each read case's text goes through
    /// <see cref="NeoDialogueTextInterpolator.Interpolate"/>, which turns a
    /// stored line into what a player sees.
    /// </summary>
    public partial class NeoVectorParityTests
    {
        private const string VariableTokenFile = "variable-token.json";

        /// <summary>
        /// A read case gives <see cref="NeoDialogueTextInterpolator.Interpolate"/>
        /// a variables table holding each id the case's parts name, whose
        /// getter returns a marker naming that id. The expected text is the
        /// case's parts with each variable written as the same marker; an
        /// exception is the SDK's answer by its type and message. A write
        /// case (parts to stored text) has no SDK twin: the SDK only reads
        /// stored lines, so those cases are counted, not run.
        /// </summary>
        [Test]
        public void VariableTokensReadAsNeoDialogueTextInterpolatorShowsThem()
        {
            JObject vectors = ReadVectors(VariableTokenFile, "neo-vectors/variable-token/1");
            var testCases = (JArray)vectors["cases"]!;
            var cases = new List<VectorCase>();
            int writes = 0;
            foreach (JObject testCase in testCases)
            {
                string name = testCase.Value<string>("name")!;
                if (testCase["write"] is not null && testCase["read"] is null)
                {
                    writes++;
                    continue;
                }
                if (testCase["read"] is not JValue { Type: JTokenType.String } read || testCase["parts"] is not JArray parts)
                {
                    cases.Add(new VectorCase(name, "the case is neither a read (text and parts) nor a write"));
                    continue;
                }
                string text = read.Value<string>()!;
                var ids = new List<string>();
                var expected = new StringBuilder();
                foreach (JObject part in parts)
                {
                    if (part.Value<string>("kind") == "variable")
                    {
                        string id = part.Value<string>("id")!;
                        ids.Add(id);
                        expected.Append(VariableMarker(id));
                    }
                    else
                    {
                        expected.Append(part.Value<string>("text"));
                    }
                }
                cases.Add(new VectorCase(name, expected.ToString(), () => InterpolatedText(text, ids)));
            }
            RunCases(VariableTokenFile, cases, testCases.Count, writes, "write cases with no SDK twin");
        }

        /// <summary>What the variables table's getter for <paramref name="id"/> returns.</summary>
        private static string VariableMarker(string id)
        {
            return "⟦" + id + "⟧";
        }

        private static string InterpolatedText(string text, List<string> ids)
        {
            var variables = new Dictionary<string, DialogueTextVariable>();
            foreach (string id in ids)
            {
                variables[id] = new DialogueTextVariable
                {
                    id = id,
                    sourcePath = id,
                    displayPath = id,
                    label = id,
                    typeInfo = StringType(),
                    getter = MarkerGetter(id),
                };
            }
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(RootData(out NeoSchemaClass _).WithUserRoot());
            var context = new NeoDialogueContext(
                "dialogue-vectors",
                groupId: null,
                trigger: null,
                primary: null,
                new Dictionary<string, object?>());
            return NeoDialogueTextInterpolator.Interpolate(
                client,
                text,
                variables,
                context,
                memoryStore: null,
                "text node",
                "node-vectors");
        }

        private static TypeInfo StringType()
        {
            return new PrimitiveTypeInfo
            {
                type = MemberKind.String,
                required = true,
            };
        }

        /// <summary>A getter returning the marker of <paramref name="id"/> as a string literal.</summary>
        private static FunctionWithReturnType MarkerGetter(string id)
        {
            return new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                typeInfo = StringType(),
                parameters = new Variable[0],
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
                                typeInfo = StringType(),
                                value = new JValue(VariableMarker(id)),
                            },
                        },
                    },
                },
            };
        }
    }
}
