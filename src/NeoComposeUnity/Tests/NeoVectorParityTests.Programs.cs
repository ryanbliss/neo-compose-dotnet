// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// T857. The program-case files: each case is a getter's IR with the
    /// classes it reads, and its answer is a value or a NeoError (its class
    /// id and message), with the debug lines and events it writes. Each case
    /// runs through <see cref="NSGetterEvaluator.Evaluate(FunctionWithReturnType, NSGetterEvaluator.Context)"/>
    /// on a client built from <c>synth-example.json</c> and the case's
    /// classes, as <c>P102QueriesDebugTests</c> builds one; number and debug
    /// text come from the SDK's <see cref="NeoNumbers.Format"/> and
    /// <see cref="NeoScriptDebug"/> through that entry.
    /// </summary>
    public partial class NeoVectorParityTests
    {
        private const string NumberTextFile = "number-text.json";
        private const string CollectionQueriesFile = "collection-queries.json";

        private const string SynthExample = "Packages/com.ryanbliss.neocompose/Tests/synth-example.json";

        /// <summary>
        /// Interpolation, concatenation and debug text of numbers: the
        /// result's text and each debug line.
        /// </summary>
        [Test]
        public void NumberTextAgreesWithTheEvaluator()
        {
            RunPrograms(NumberTextFile, "neo-vectors/number-text/1");
        }

        /// <summary>
        /// Aggregation and keyed queries over collections, with their errors
        /// and the debug lines their callbacks write.
        /// </summary>
        [Test]
        public void CollectionQueriesAgreeWithTheEvaluator()
        {
            RunPrograms(CollectionQueriesFile, "neo-vectors/collection-queries/1");
        }

        private static void RunPrograms(string file, string format)
        {
            JObject vectors = ReadVectors(file, format, FloatParseHandling.Double);
            var testCases = (JArray)vectors["cases"]!;
            string document = File.ReadAllText(SynthExample);
            var cases = new List<VectorCase>();
            foreach (JObject testCase in testCases)
            {
                string name = testCase.Value<string>("name")!;
                string? refusal = ProgramRefusal(testCase);
                if (refusal is not null)
                {
                    cases.Add(new VectorCase(name, refusal));
                    continue;
                }
                cases.Add(new VectorCase(
                    name,
                    ExpectedProgramAnswer(testCase),
                    () => ProgramAnswer(testCase, document)));
            }
            RunCases(file, cases, testCases.Count);
        }

        /// <summary>
        /// A program case runs only with IR (a getter with an instruction
        /// list) and exactly one of a result and an error.
        /// </summary>
        private static string? ProgramRefusal(JObject testCase)
        {
            if (testCase["getter"] is not JObject getter)
            {
                return "the case has no getter IR";
            }
            if (getter["instructions"] is not JArray)
            {
                return "the case's getter has no instruction list";
            }
            bool hasResult = testCase["result"] is JObject;
            bool hasError = testCase["error"] is JObject;
            if (hasResult == hasError)
            {
                return "the case states both or neither of a result and an error";
            }
            return null;
        }

        // ------------------------------------------------------------------
        // The answer as the file writes it and as the SDK gives it, in one
        // text: the value (or 'error <class id> <message>'), then the logs
        // and the debug events when there are any.
        // ------------------------------------------------------------------

        private static string ExpectedProgramAnswer(JObject testCase)
        {
            string answer = testCase["error"] is JObject error
                ? ErrorAnswer(error.Value<string>("class")!, error.Value<string>("message")!)
                : ExpectedValue(testCase["result"]!);
            return answer
                + LogsAnswer(testCase["logs"] as JArray ?? new JArray())
                + EventsAnswer(testCase["events"] as JArray ?? new JArray());
        }

        private static string ProgramAnswer(JObject testCase, string document)
        {
            FunctionWithReturnType getter;
            try
            {
                getter = JsonConvert.DeserializeObject<FunctionWithReturnType>(testCase["getter"]!.ToString(Formatting.None))!;
            }
            catch (Exception exception)
            {
                return $"IR unreadable: {exception.GetType().Name}: {exception.Message}";
            }

            using NeoClient client = NeoTestSaveStack.LoadClient(CaseDocument(document, testCase["classes"] as JArray));
            var logs = new List<string>();
            var events = new List<NeoScriptDebugEvent>();
            var ctx = new NSGetterEvaluator.Context(client, null, null)
            {
                DebugSink = value =>
                {
                    logs.Add(value.Message);
                    events.Add(value);
                },
            };
            JToken? expected = testCase["result"];
            string answer;
            try
            {
                answer = SdkValue(NSGetterEvaluator.Evaluate(getter, ctx), expected);
            }
            catch (NSGetterRuntimeError error)
            {
                answer = ErrorAnswer(error.Payload.ClassId, error.Payload.Message);
            }
            var serializer = JsonSerializer.Create(new JsonSerializerSettings
            {
                NullValueHandling = NullValueHandling.Ignore,
                ContractResolver = new CamelCasePropertyNamesContractResolver(),
            });
            return answer
                + LogsAnswer(new JArray(logs.ToArray()))
                + EventsAnswer(JArray.FromObject(events, serializer));
        }

        /// <summary>
        /// <c>synth-example.json</c> with the case's classes added, each with
        /// the service fields the file leaves out (its project id and times),
        /// as upstream's fixture writes its classes.
        /// </summary>
        private static string CaseDocument(string document, JArray? classes)
        {
            if (classes is null || classes.Count == 0)
            {
                return document;
            }
            JObject project = JObject.Parse(document);
            string projectId = project["project"]!.Value<string>("id")!;
            foreach (JObject schemaClass in classes)
            {
                var record = (JObject)schemaClass.DeepClone();
                record["projectId"] ??= projectId;
                record["createdAt"] ??= 0;
                record["updatedAt"] ??= 0;
                project["classes"]![record.Value<string>("id")!] = record;
            }
            return project.ToString(Formatting.None);
        }

        private static string ErrorAnswer(string classId, string message)
        {
            return $"error {classId} {JsonConvert.ToString(message)}";
        }

        private static string LogsAnswer(JArray logs)
        {
            return logs.Count == 0 ? "" : "; logs " + logs.ToString(Formatting.None);
        }

        private static string EventsAnswer(JArray events)
        {
            return events.Count == 0 ? "" : "; events " + Canonical(events).ToString(Formatting.None);
        }

        /// <summary>The token with every object's properties in name order.</summary>
        private static JToken Canonical(JToken token)
        {
            switch (token)
            {
                case JObject entry:
                    var sorted = new JObject();
                    foreach (JProperty property in entry.Properties().OrderBy(property => property.Name, StringComparer.Ordinal))
                    {
                        sorted.Add(property.Name, Canonical(property.Value));
                    }
                    return sorted;
                case JArray entries:
                    return new JArray(entries.Select(Canonical));
                default:
                    return token.DeepClone();
            }
        }

        /// <summary>
        /// A result as the file writes it: <c>{ int }</c>, <c>{ float }</c>
        /// (float32 bits), <c>{ text }</c>, <c>{ bool }</c>,
        /// <c>{ decimal }</c>, <c>{ enum }</c> (the option id),
        /// <c>{ null: true }</c> or <c>{ list }</c>.
        /// </summary>
        private static string ExpectedValue(JToken result)
        {
            JProperty value = ((JObject)result).Properties().Single();
            switch (value.Name)
            {
                case "int":
                    return "int " + value.Value.Value<long>().ToString(CultureInfo.InvariantCulture);
                case "float":
                    return "float " + NormalizedBits(value.Value.Value<string>()!);
                case "text":
                    return "text " + JsonConvert.ToString(value.Value.Value<string>());
                case "bool":
                    return value.Value.Value<bool>() ? "bool true" : "bool false";
                case "decimal":
                    return "decimal " + value.Value.Value<string>();
                case "enum":
                    return "enum " + value.Value.Value<string>();
                case "null":
                    return "null";
                case "list":
                    return "list [" + string.Join(", ", ((JArray)value.Value).Select(ExpectedValue)) + "]";
                default:
                    throw new InvalidOperationException($"Unknown result kind '{value.Name}'");
            }
        }

        /// <summary>
        /// The SDK's value written as <see cref="ExpectedValue"/> writes the
        /// file's. The SDK's values carry no NeoScript type (a number is a
        /// CLR number, a decimal or text a string, an enum its list of option
        /// ids), so the file's kind at the same place says which to write; a
        /// value that cannot be that kind is written as what it is.
        /// </summary>
        private static string SdkValue(object? value, JToken? expected)
        {
            string? kind = expected is JObject result ? result.Properties().Single().Name : null;
            switch (value)
            {
                case null:
                    return "null";
                case bool flag:
                    return flag ? "bool true" : "bool false";
                case string text:
                    return kind switch
                    {
                        "decimal" => "decimal " + text,
                        "enum" => "enum " + text,
                        _ => "text " + JsonConvert.ToString(text),
                    };
                case decimal number:
                    return "decimal " + number.ToString(CultureInfo.InvariantCulture);
                case sbyte or byte or short or ushort or int or uint or long or ulong:
                    long integer = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                    return kind == "float"
                        ? "float " + Float32Bits(integer)
                        : "int " + integer.ToString(CultureInfo.InvariantCulture);
                case float or double:
                    double real = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                    if (kind == "int" && System.Math.Floor(real) == real && System.Math.Abs(real) < 9.007199254740992E15)
                    {
                        return "int " + ((long)real).ToString(CultureInfo.InvariantCulture);
                    }
                    return kind == "int"
                        ? "number " + real.ToString("R", CultureInfo.InvariantCulture)
                        : "float " + Float32Bits((float)real);
                case IEnumerable entries and not IDictionary:
                    var items = entries.Cast<object?>().ToList();
                    if (kind == "enum" && items.Count == 1 && items[0] is string option)
                    {
                        return "enum " + option;
                    }
                    var expectedItems = kind == "list" ? (JArray)expected!["list"]! : null;
                    var written = new List<string>();
                    for (int index = 0; index < items.Count; index++)
                    {
                        JToken? expectedItem = expectedItems is not null && index < expectedItems.Count ? expectedItems[index] : null;
                        written.Add(SdkValue(items[index], expectedItem));
                    }
                    return "list [" + string.Join(", ", written) + "]";
                default:
                    return $"{value.GetType().Name} {JsonConvert.SerializeObject(value)}";
            }
        }
    }
}
