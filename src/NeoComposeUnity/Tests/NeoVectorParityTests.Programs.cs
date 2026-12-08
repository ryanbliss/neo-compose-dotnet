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
    /// T857, T885. The program-case files: each case is a getter's IR with
    /// the declaration records it reads, and its answer is a value or a
    /// NeoError (its class id and its message, or a part of it), with the
    /// debug lines and events it writes. Each case runs through
    /// <see cref="NSGetterEvaluator.Evaluate(FunctionWithReturnType, NSGetterEvaluator.Context)"/>
    /// on a client built for it. A case without a project record runs on
    /// <c>synth-example.json</c> with the case's records added, as
    /// <c>P102QueriesDebugTests</c> builds one; a case with one runs on a
    /// document of its own records and values, with its root derived from
    /// them, as <c>NeoConstructorParityTests</c> builds one. Number and debug
    /// text come from the SDK's <see cref="NeoNumbers.Format"/> and
    /// <see cref="NeoScriptDebug"/> through that entry.
    /// </summary>
    public partial class NeoVectorParityTests
    {
        private const string NumberTextFile = "number-text.json";
        private const string CollectionQueriesFile = "collection-queries.json";
        private const string TextFile = "text.json";
        private const string ArithmeticFile = "arithmetic.json";
        private const string VectorMathFile = "vector-math.json";
        private const string BitwiseFile = "bitwise.json";
        private const string MathFunctionsFile = "math-functions.json";
        private const string ControlFlowFile = "control-flow.json";
        private const string ConstructionOrderFile = "construction-order.json";

        private const string SynthExample = "Packages/com.ryanbliss.neocompose/Tests/synth-example.json";

        /// <summary>
        /// An export upstream's tests read in place; its script-runtime
        /// error classes, as every <c>neo export</c> writes them, are the
        /// error classes of the base document.
        /// </summary>
        private const string ErrorClassExport = "Packages/com.ryanbliss.neocompose/Tests/evaluation-order-parity-export.json";

        /// <summary>
        /// The declaration collections a case may carry, each a list of
        /// records whose functions the case's <c>functions</c> holds by id.
        /// </summary>
        private static readonly string[] RecordCollections = { "classes", "members", "constructors" };

        /// <summary>
        /// <c>text.json</c>'s Parse cases of long texts at or beside the
        /// midpoint between two float32 values. The SDK's answer to each is
        /// written to the test's output whether or not it agrees, so the
        /// report can give Mono's parse of them.
        /// </summary>
        private static readonly string[] MidpointTexts =
        {
            "pin: FloatParseWide",
            "pin: FloatTryParseWide",
            "pin: FloatParseNear",
            "pin: FloatTryParseNear",
            "pin: FloatParseLong",
            "pin: FloatTryParseLong",
        };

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

        /// <summary>
        /// The string library, Parse, TryParse and ToString(format), with
        /// the NeoError class an authored catch matches.
        /// </summary>
        [Test]
        public void TextAgreesWithTheEvaluator()
        {
            RunPrograms(TextFile, "neo-vectors/text/1", MidpointTexts);
        }

        /// <summary>Typed int and float arithmetic, signed zero and decimal Sign.</summary>
        [Test]
        public void ArithmeticAgreesWithTheEvaluator()
        {
            RunPrograms(ArithmeticFile, "neo-vectors/arithmetic/1");
        }

        /// <summary>Vector2, Vector3 and Color operations, each component by its float32 bits.</summary>
        [Test]
        public void VectorMathAgreesWithTheEvaluator()
        {
            RunPrograms(VectorMathFile, "neo-vectors/vector-math/1");
        }

        /// <summary>The bitwise operators and their operand check.</summary>
        [Test]
        public void BitwiseAgreesWithTheEvaluator()
        {
            RunPrograms(BitwiseFile, "neo-vectors/bitwise/1");
        }

        /// <summary>Math outside the kernel, with its error classes.</summary>
        [Test]
        public void MathFunctionsAgreeWithTheEvaluator()
        {
            RunPrograms(MathFunctionsFile, "neo-vectors/math-functions/1");
        }

        /// <summary>Loops, switch, try and throw.</summary>
        [Test]
        public void ControlFlowAgreesWithTheEvaluator()
        {
            RunPrograms(ControlFlowFile, "neo-vectors/control-flow/1");
        }

        /// <summary>
        /// Member initializer, constructor body and call-site block: the
        /// constructed value's stated fields, read from its session row.
        /// </summary>
        [Test]
        public void ConstructionOrderAgreesWithTheEvaluator()
        {
            RunPrograms(ConstructionOrderFile, "neo-vectors/construction-order/1");
        }

        private static void RunPrograms(string file, string format, string[]? reported = null)
        {
            JObject vectors = ReadVectors(file, format, FloatParseHandling.Double);
            var testCases = (JArray)vectors["cases"]!;
            string document = BaseDocument();
            var cases = new List<VectorCase>();
            foreach (JObject testCase in testCases)
            {
                string name = testCase.Value<string>("name")!;
                string? refusal = ProgramRefusal(testCase);
                JObject? records = null;
                if (refusal is null)
                {
                    try
                    {
                        records = CaseRecords(testCase);
                    }
                    catch (InvalidDataException exception)
                    {
                        refusal = exception.Message;
                    }
                }
                if (refusal is not null)
                {
                    cases.Add(new VectorCase(name, refusal));
                    continue;
                }
                cases.Add(new VectorCase(
                    name,
                    ExpectedProgramAnswer(testCase),
                    () => ProgramAnswer(testCase, records!, document)));
            }
            RunCases(file, cases, testCases.Count, reported: reported);
        }

        /// <summary>
        /// A program case runs only with IR (a getter with an instruction
        /// list), exactly one of a result and an error, and an error that
        /// states exactly one of its message and a part of it.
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
            if (testCase["error"] is JObject error && (error["message"] is null) == (error["contains"] is null))
            {
                return "the case's error states both or neither of a message and a part of one";
            }
            return null;
        }

        // ------------------------------------------------------------------
        // The client a case runs on. The file stores each declaration as a
        // resolved record: the service's project id and times dropped, each
        // code text its digest, and each function moved into the case's
        // `functions` under `<collection>/<record id><JSON pointer>`, the
        // record naming that id in its place. The SDK reads export records,
        // so each function goes back to its place and the service fields
        // come back as upstream's fixtures write them.
        // ------------------------------------------------------------------

        /// <summary>
        /// The case's records by collection, each function back in its
        /// place. Throws <see cref="InvalidDataException"/> for a record
        /// without an id, or for a function no record names in its place.
        /// </summary>
        private static JObject CaseRecords(JObject testCase)
        {
            var functions = testCase["functions"] as JObject ?? new JObject();
            var placed = new HashSet<string>(StringComparer.Ordinal);
            var records = new JObject();
            foreach (string collection in RecordCollections)
            {
                var list = new JArray();
                foreach (JToken entry in testCase[collection] as JArray ?? new JArray())
                {
                    if (entry is not JObject record || record.Value<string>("id") is not string id)
                    {
                        throw new InvalidDataException($"a record of its {collection} has no id");
                    }
                    list.Add(WithFunctions(record, $"{collection}/{id}", functions, placed));
                }
                records[collection] = list;
            }
            foreach (JProperty function in functions.Properties())
            {
                if (!placed.Contains(function.Name))
                {
                    throw new InvalidDataException($"no record names its function '{function.Name}' in its place");
                }
            }
            return records;
        }

        /// <summary>
        /// A copy of <paramref name="token"/>, found at <paramref name="path"/>,
        /// with each string that names the function stored under its own
        /// path replaced by that function.
        /// </summary>
        private static JToken WithFunctions(JToken token, string path, JObject functions, HashSet<string> placed)
        {
            switch (token)
            {
                case JObject entry:
                    var copy = new JObject();
                    foreach (JProperty property in entry.Properties())
                    {
                        string key = property.Name.Replace("~", "~0").Replace("/", "~1");
                        copy.Add(property.Name, WithFunctions(property.Value, path + "/" + key, functions, placed));
                    }
                    return copy;
                case JArray entries:
                    var items = new JArray();
                    for (int index = 0; index < entries.Count; index++)
                    {
                        string key = index.ToString(CultureInfo.InvariantCulture);
                        items.Add(WithFunctions(entries[index], path + "/" + key, functions, placed));
                    }
                    return items;
                default:
                    if (token.Type == JTokenType.String
                        && token.Value<string>() == path
                        && functions[path] is JObject function)
                    {
                        placed.Add(path);
                        return function.DeepClone();
                    }
                    return token.DeepClone();
            }
        }

        /// <summary>
        /// The client the case runs on. A case that states a project record
        /// names every root, so its own records and values are the whole
        /// document, read as <c>NeoConstructorParityTests</c> reads its
        /// fixture's; any other case adds its records to
        /// <c>synth-example.json</c>.
        /// </summary>
        private static NeoClient CaseClient(JObject testCase, JObject records, string document)
        {
            if (testCase["project"] is not JObject project)
            {
                return NeoTestSaveStack.LoadClient(CaseDocument(document, records));
            }
            string projectId = project.Value<string>("id")!;
            var schema = new JObject
            {
                ["metadata"] = new JObject
                {
                    ["schemaVersion"] = NeoProjectExportContract.CurrentSchemaVersion,
                    ["projectId"] = projectId,
                    ["versionId"] = "neo-vectors-version",
                },
                ["project"] = project.DeepClone(),
                ["variantFolders"] = new JObject(),
                ["internalRecordRelations"] = new JObject(),
                ["enums"] = new JObject(),
            };
            foreach (string collection in RecordCollections)
            {
                var keyed = new JObject();
                foreach (JObject record in (JArray)records[collection]!)
                {
                    keyed[record.Value<string>("id")!] = WithServiceFields(record, projectId);
                }
                schema[collection] = keyed;
            }
            var values = new JObject();
            foreach (JObject value in testCase["values"] as JArray ?? new JArray())
            {
                values[value.Value<string>("id")!] = ExportValue(value, projectId);
            }
            schema["values"] = values;
            return NeoTestSaveStack.ClientFromSchema(NeoTestExport.Read(schema.ToString(Formatting.None)));
        }

        /// <summary>
        /// <c>synth-example.json</c> with the NeoError classes every export
        /// holds: the script-runtime classes of
        /// <see cref="ErrorClassExport"/> that are NeoError or derive from
        /// it, with their members and constructors. The SDK reads an error
        /// class (the class a catch names, say) from the export's records,
        /// where our runtime knows it without one, so a case whose IR names
        /// one may carry no record of it.
        /// </summary>
        private static string BaseDocument()
        {
            JObject document = JObject.Parse(File.ReadAllText(SynthExample));
            JObject export = JObject.Parse(File.ReadAllText(ErrorClassExport));
            string projectId = document["project"]!.Value<string>("id")!;
            var classes = (JObject)export["classes"]!;
            foreach (JProperty entry in classes.Properties())
            {
                var record = (JObject)entry.Value;
                if (record["system"]?.Value<string>("kind") != "scriptRuntime" || !DerivesFromNeoError(entry.Name, classes))
                {
                    continue;
                }
                document["classes"]![entry.Name] = WithProject(record, projectId);
                foreach (JProperty member in ((JObject)record["schema"]!).Properties())
                {
                    string memberId = member.Value.Value<string>()!;
                    document["members"]![memberId] = WithProject((JObject)export["members"]![memberId]!, projectId);
                }
                foreach (JToken constructor in record["constructorIds"] as JArray ?? new JArray())
                {
                    string constructorId = constructor.Value<string>()!;
                    document["constructors"]![constructorId] = WithProject((JObject)export["constructors"]![constructorId]!, projectId);
                }
            }
            return document.ToString(Formatting.None);
        }

        private static bool DerivesFromNeoError(string classId, JObject classes)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (string? id = classId; id is not null && seen.Add(id); id = classes[id]?.Value<string>("extendsClassId"))
            {
                if (id == NeoErrorContract.NeoError)
                {
                    return true;
                }
            }
            return false;
        }

        private static JObject WithProject(JObject record, string projectId)
        {
            var copy = (JObject)record.DeepClone();
            copy["projectId"] = projectId;
            return copy;
        }

        /// <summary>
        /// The base document with the case's records added, each with the
        /// service fields the file leaves out.
        /// </summary>
        private static string CaseDocument(string document, JObject records)
        {
            if (RecordCollections.All(collection => ((JArray)records[collection]!).Count == 0))
            {
                return document;
            }
            JObject project = JObject.Parse(document);
            string projectId = project["project"]!.Value<string>("id")!;
            foreach (string collection in RecordCollections)
            {
                foreach (JObject record in (JArray)records[collection]!)
                {
                    project[collection]![record.Value<string>("id")!] = WithServiceFields(record, projectId);
                }
            }
            return project.ToString(Formatting.None);
        }

        /// <summary>
        /// The record with the service fields T856's and T859's Amendment 02
        /// left out (its project id, and times of 0), as upstream's fixtures
        /// write their records.
        /// </summary>
        private static JObject WithServiceFields(JObject record, string projectId)
        {
            var copy = (JObject)record.DeepClone();
            copy["projectId"] ??= projectId;
            copy["createdAt"] ??= 0;
            copy["updatedAt"] ??= 0;
            return copy;
        }

        /// <summary>
        /// A resolved value row as the export's value record: its id, the
        /// row's fields and the service fields. The resolved row states an
        /// object made by no constructor as empty <c>constructorArgs</c> and
        /// a null <c>instanceConstructorId</c>; the export, like upstream's
        /// fixture document, writes neither. The row's owner (a root's
        /// global row, or a field's slot) is already what the member and
        /// object records that name the row say.
        /// </summary>
        private static JObject ExportValue(JObject value, string projectId)
        {
            var row = (JObject)value["row"]!;
            bool noConstructor = row["instanceConstructorId"]?.Type == JTokenType.Null
                && row["constructorArgs"] is JObject { Count: 0 };
            var record = new JObject
            {
                ["id"] = value["id"]!.DeepClone(),
                ["projectId"] = projectId,
            };
            foreach (JProperty property in row.Properties())
            {
                if (noConstructor && property.Name is "instanceConstructorId" or "constructorArgs")
                {
                    continue;
                }
                record[property.Name] = property.Value.DeepClone();
            }
            record["createdAt"] = 0;
            record["updatedAt"] = 0;
            return record;
        }

        // ------------------------------------------------------------------
        // The answer as the file writes it and as the SDK gives it, in one
        // text: the value (or 'error <class id> <message>'), then the logs
        // and the debug events when there are any.
        // ------------------------------------------------------------------

        private static string ExpectedProgramAnswer(JObject testCase)
        {
            string answer = testCase["error"] is JObject error
                ? ExpectedError(error)
                : ExpectedValue(testCase["result"]!);
            return answer
                + LogsAnswer(testCase["logs"] as JArray ?? new JArray())
                + EventsAnswer(testCase["events"] as JArray ?? new JArray());
        }

        private static string ProgramAnswer(JObject testCase, JObject records, string document)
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

            using NeoClient client = CaseClient(testCase, records, document);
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
            if (testCase["project"] is JObject)
            {
                // As NeoConstructorParityTests: __root__ from the project's
                // root members, so a body can read root.Save.
                ctx = ctx.WithRoot(NeoScriptValueMarshaller.ResolveRoot(client, ctx));
            }
            // A case that expects an error is answered, where the SDK gives a
            // value instead, in the kind the getter returns.
            JToken? expected = testCase["result"] ?? ReturnKind(getter);
            var expectedError = testCase["error"] as JObject;
            string answer;
            try
            {
                object? value = NSGetterEvaluator.Evaluate(getter, ctx);
                answer = expected?["fields"] is JObject fields
                    ? ConstructedAnswer(client, ctx, value, fields)
                    : SdkValue(value, expected);
            }
            catch (NSGetterRuntimeError error)
            {
                answer = SdkError(error.Payload.ClassId, error.Payload.Message, error.Message, expectedError);
            }
            catch (Exception exception) when (expectedError is not null && expectedError["class"] is null)
            {
                // A case that states no class takes any exception's message,
                // as upstream's constructor harness does.
                answer = SdkError(null, exception.Message, exception.Message, expectedError);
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
        /// The getter's return type as a result of no value, which
        /// <see cref="SdkValue"/> reads only for its kind; null for a type
        /// that is not a number.
        /// </summary>
        private static JObject? ReturnKind(FunctionWithReturnType getter)
        {
            return getter.typeInfo?.type switch
            {
                MemberKind.Int => new JObject { ["int"] = null },
                MemberKind.Float => new JObject { ["float"] = null },
                _ => null,
            };
        }

        /// <summary>
        /// An error as the file writes it: <c>error [class id] "message"</c>,
        /// or <c>error [class id] containing "part"</c> where the file states
        /// only a part of the message. The class is left out where the file
        /// states none.
        /// </summary>
        private static string ExpectedError(JObject error)
        {
            return ErrorAnswer(
                error.Value<string>("class"),
                error["message"] is JToken message
                    ? JsonConvert.ToString(message.Value<string>())
                    : "containing " + JsonConvert.ToString(error.Value<string>("contains")));
        }

        /// <summary>
        /// The SDK's error written as <see cref="ExpectedError"/> writes the
        /// file's: its class unless the file states none, and the stated
        /// part where the file states only a part and the SDK's message holds
        /// it (either the error's own message or <paramref name="shown"/>, the
        /// exception's text with its frames, as upstream's harness reads it);
        /// otherwise the SDK's whole message.
        /// </summary>
        private static string SdkError(string? classId, string message, string shown, JObject? expected)
        {
            string? stated = expected is not null && expected["class"] is null ? null : classId;
            string? contains = expected?.Value<string>("contains");
            return contains is not null && (message.Contains(contains) || shown.Contains(contains))
                ? ErrorAnswer(stated, "containing " + JsonConvert.ToString(contains))
                : ErrorAnswer(stated, JsonConvert.ToString(message));
        }

        private static string ErrorAnswer(string? classId, string text)
        {
            return classId is null ? $"error {text}" : $"error {classId} {text}";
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
        /// <c>{ null: true }</c>, <c>{ list }</c>, <c>{ vector }</c> (each
        /// component a result) or <c>{ fields }</c> (a constructed value's
        /// stated fields, each a result).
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
                case "vector":
                    return "vector {" + string.Join(", ", ((JObject)value.Value).Properties().Select(component => component.Name + ": " + ExpectedValue(component.Value))) + "}";
                case "fields":
                    return "fields {" + string.Join(", ", ((JObject)value.Value).Properties().Select(field => field.Name + ": " + ExpectedValue(field.Value))) + "}";
                default:
                    throw new InvalidOperationException($"Unknown result kind '{value.Name}'");
            }
        }

        /// <summary>
        /// The SDK's value written as <see cref="ExpectedValue"/> writes the
        /// file's. The SDK's values carry no NeoScript type (a number is a
        /// CLR number, a decimal or text a string, an enum its list of option
        /// ids, a vector's components doubles), so the file's kind at the
        /// same place says which to write; a value that cannot be that kind
        /// is written as what it is.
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
                case NeoVector3Value vector:
                    return VectorAnswer(expected, ("x", vector.x), ("y", vector.y), ("z", vector.z));
                case NeoVector2Value vector:
                    return VectorAnswer(expected, ("x", vector.x), ("y", vector.y));
                case NeoColorValue color:
                    return VectorAnswer(expected, ("r", color.r), ("g", color.g), ("b", color.b), ("a", color.a));
                case sbyte or byte or short or ushort or int or uint or long or ulong:
                    long integer = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                    return kind == "float"
                        ? "float " + Float32Bits(integer)
                        : "int " + integer.ToString(CultureInfo.InvariantCulture);
                case float or double:
                    double real = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                    if (kind == "int" && System.Math.Floor(real) == real && System.Math.Abs(real) <= 9.007199254740992E15)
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

        /// <summary>
        /// A vector or Color by its own components, each written as the
        /// file's component of that name says.
        /// </summary>
        private static string VectorAnswer(JToken? expected, params (string name, double value)[] components)
        {
            var stated = expected?["vector"] as JObject;
            return "vector {"
                + string.Join(", ", components.Select(component => component.name + ": " + SdkValue(component.value, stated?[component.name])))
                + "}";
        }

        /// <summary>
        /// A constructed value's stated fields, read from the session row
        /// behind it as <c>NeoConstructorParityTests</c>'
        /// <c>RequireConstructedRoot</c> and <c>AssertFieldMatches</c> read
        /// them.
        /// </summary>
        private static string ConstructedAnswer(NeoClient client, NSGetterEvaluator.Context ctx, object? value, JObject fields)
        {
            if (value is null)
            {
                return "null";
            }
            string? valueId = NSGetterEvaluator.FindRowIdByReference(value, ctx);
            if (valueId is null)
            {
                return $"a value with no row: {value.GetType().Name}";
            }
            if (!client.TryGetValue(NeoValueOwnership.Session, valueId, out ObjectMemberValue? row))
            {
                return $"row '{valueId}', not a session class row";
            }
            return FieldsAnswer(client, row!, fields);
        }

        private static string FieldsAnswer(NeoClient client, ObjectMemberValue row, JObject fields)
        {
            var written = new List<string>();
            foreach (JProperty field in fields.Properties())
            {
                if (row.value is null || !row.value.TryGetValue(field.Name, out string childId))
                {
                    written.Add(field.Name + ": absent");
                }
                else if (!client.TryGetValue(NeoValueOwnership.Session, childId, out MemberValue? child))
                {
                    written.Add(field.Name + ": no session row");
                }
                else
                {
                    written.Add(field.Name + ": " + RowAnswer(client, child!, field.Value));
                }
            }
            return "fields {" + string.Join(", ", written) + "}";
        }

        /// <summary>
        /// A stored row written as <see cref="ExpectedValue"/> writes the
        /// file's result at the same place. A cleared row of any kind is
        /// null, as upstream's harness reads an assigned null.
        /// </summary>
        private static string RowAnswer(NeoClient client, MemberValue row, JToken expected)
        {
            switch (row)
            {
                case NullMemberValue:
                    return "null";
                case StringMemberValue text:
                    return text.value is null ? "null" : SdkValue(text.value, expected);
                case NumberMemberValue number:
                    return number.value is null ? "null" : SdkValue(number.value.Value, expected);
                case BoolMemberValue flag:
                    return flag.value is null ? "null" : SdkValue(flag.value.Value, expected);
                case ObjectMemberValue record:
                    if (record.value is null)
                    {
                        return "null";
                    }
                    return expected["fields"] is JObject fields
                        ? FieldsAnswer(client, record, fields)
                        : $"an object of {record.value.Count} fields";
                case ArrayMemberValue list:
                    if (list.value is null)
                    {
                        return "null";
                    }
                    var expectedItems = expected["list"] as JArray;
                    var written = new List<string>();
                    for (int index = 0; index < list.value.Length; index++)
                    {
                        JToken? expectedItem = expectedItems is not null && index < expectedItems.Count ? expectedItems[index] : null;
                        if (!client.TryGetValue(NeoValueOwnership.Session, list.value[index], out MemberValue? entry))
                        {
                            written.Add("no session row");
                        }
                        else
                        {
                            written.Add(expectedItem is null ? entry!.GetType().Name : RowAnswer(client, entry!, expectedItem));
                        }
                    }
                    return "list [" + string.Join(", ", written) + "]";
                default:
                    return row.GetType().Name;
            }
        }
    }
}
