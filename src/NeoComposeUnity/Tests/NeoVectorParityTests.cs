// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using JsonMember = NeoCompose.Runtime.Json.Member;

namespace NeoCompose.Tests
{
    /// <summary>
    /// T754, T857, T884, T885. The language-neutral vector files the TypeScript
    /// packages publish (vendored byte for byte under <c>NeoVectors/</c>,
    /// each one's source in <c>NeoVectors/SOURCE.json</c>) run against the
    /// SDK's own hand-written rules: <see cref="NeoDecimalValues.GetViolation"/>,
    /// <see cref="NeoDecimalMath"/>, <see cref="NeoMathKernel"/>,
    /// <see cref="NeoRandom"/> and <see cref="NeoSetEntryKey"/> here; the
    /// program cases through <see cref="NSGetterEvaluator.Evaluate(FunctionWithReturnType, NSGetterEvaluator.Context)"/>
    /// in <c>NeoVectorParityTests.Programs.cs</c>; member chains, storage
    /// placement and the export tables in
    /// <c>NeoVectorParityTests.Declarations.cs</c>; and the dialogue variable
    /// token in <c>NeoVectorParityTests.Dialogue.cs</c>. Every case agrees, or
    /// <c>NeoVectors/differences.json</c> names it with the SDK's answer and
    /// the kind of the difference. An unlisted disagreement fails, a listed
    /// case that now agrees fails, and a listed case whose SDK answer changed
    /// fails.
    /// </summary>
    public partial class NeoVectorParityTests
    {
        private const string VectorRoot = "Packages/com.ryanbliss.neocompose/Tests/NeoVectors";

        private const string DecimalTextFile = "decimal-text.json";
        private const string DecimalArithmeticFile = "decimal-arithmetic.json";
        private const string MathFile = "math.json";
        private const string RandomFile = "random.json";
        private const string SetKeysFile = "set-keys.json";

        private const string SourceFile = "SOURCE.json";
        private const string DifferencesFile = "differences.json";

        /// <summary>The two kinds of a recorded difference.</summary>
        private static readonly string[] DifferenceKinds = { "game", "message" };

        private static readonly string[] MathFunctions =
        {
            "pow",
            "exp",
            "log",
            "log10",
            "sin",
            "cos",
            "tan",
            "asin",
            "acos",
            "atan",
            "atan2",
        };

        /// <summary>A float32 NaN's bits as the vector files write any NaN.</summary>
        private const string NaNBits = "7fc00000";

        /// <summary>
        /// <c>SOURCE.json</c>'s entries are exactly the vector files in
        /// <c>NeoVectors/</c>, each with its own commit, and each file's
        /// SHA-256 is the one recorded; every entry of
        /// <c>differences.json</c> names a vendored file and a kind.
        /// </summary>
        [Test, Order(0)]
        public void EachVendoredFileHasItsRecordedDigest()
        {
            JObject source = ReadJson(SourceFile);
            Assert.IsNull(source["commit"], "SOURCE.json records a commit per file, none for all of them");
            var failures = new List<string>();
            var recorded = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (JObject entry in (JArray)source["files"]!)
            {
                string file = entry.Value<string>("file")!;
                if (!recorded.TryAdd(file, entry.Value<string>("sha256")!))
                {
                    failures.Add($"SOURCE.json records {file} twice");
                }
                string? commit = entry.Value<string>("commit");
                if (commit is null || commit.Length != 40)
                {
                    failures.Add($"SOURCE.json records no full commit for {file}");
                }
                if (string.IsNullOrEmpty(entry.Value<string>("path")))
                {
                    failures.Add($"SOURCE.json records no path for {file}");
                }
            }

            var onDisk = new List<string>();
            foreach (string path in Directory.GetFiles(VectorRoot, "*.json"))
            {
                string file = Path.GetFileName(path);
                if (file != SourceFile && file != DifferencesFile)
                {
                    onDisk.Add(file);
                }
            }
            CollectionAssert.AreEquivalent(onDisk, recorded.Keys, "SOURCE.json records exactly the vector files in NeoVectors/");

            foreach (string file in onDisk)
            {
                string actual = Sha256(File.ReadAllBytes(Path.Combine(VectorRoot, file)));
                if (actual != recorded[file])
                {
                    failures.Add($"{file}: SHA-256 {actual}, SOURCE.json records {recorded[file]}");
                }
            }

            foreach (JObject entry in (JArray)ReadJson(DifferencesFile)["differences"]!)
            {
                string file = entry.Value<string>("file")!;
                if (!recorded.ContainsKey(file))
                {
                    failures.Add($"differences.json names '{file}', which is not a vendored vector file");
                }
                string? kind = entry.Value<string>("kind");
                if (kind is null || Array.IndexOf(DifferenceKinds, kind) < 0)
                {
                    failures.Add($"differences.json gives [{entry.Value<string>("case")}] of {file} the kind '{kind}', not game or message");
                }
            }

            if (failures.Count > 0)
            {
                Assert.Fail(string.Join("\n", failures));
            }
        }

        /// <summary>
        /// Which text is a decimal: <c>ok</c>, <c>syntax</c>, <c>scale</c>
        /// and <c>digits</c> are <see cref="NeoDecimalValues.GetViolation"/>'s
        /// None, NonCanonical, ScaleTooLarge and TooManySignificantDigits.
        /// </summary>
        [Test]
        public void DecimalTextAgreesWithGetViolation()
        {
            JObject vectors = ReadVectors(DecimalTextFile, "neo-vectors/decimal-text/1");
            var cases = new List<VectorCase>();
            foreach (JObject testCase in (JArray)vectors["cases"]!)
            {
                string text = testCase.Value<string>("text")!;
                cases.Add(new VectorCase(
                    testCase.Value<string>("name")!,
                    testCase.Value<string>("answer")!,
                    () => DecimalTextAnswer(NeoDecimalValues.GetViolation(text))));
            }
            RunCases(DecimalTextFile, cases, ((JArray)vectors["cases"]!).Count);
        }

        /// <summary>
        /// Decimal arithmetic through <see cref="NeoDecimalMath"/>'s public
        /// operations; an error name is the exception the SDK throws. Version
        /// 2 adds Min and Max, ToDecimal (<see cref="NeoDecimalMath.FromFloat"/>
        /// of a double written as its sixteen hex digits) and ToFloat
        /// (<see cref="NeoDecimalMath.ToFloat"/>'s double made a float32, as
        /// NeoScript's float holds it, compared by its bits).
        /// </summary>
        [Test]
        public void DecimalArithmeticAgreesWithNeoDecimalMath()
        {
            JObject vectors = ReadVectors(DecimalArithmeticFile, "neo-vectors/decimal-arithmetic/2");
            var cases = new List<VectorCase>();
            foreach (JObject testCase in (JArray)vectors["cases"]!)
            {
                string op = testCase.Value<string>("op")!;
                JArray args = (JArray)testCase["args"]!;
                string expected = testCase["error"] is { } error
                    ? "error " + error.Value<string>()
                    : "result " + Text(testCase["result"]!);
                cases.Add(new VectorCase(
                    testCase.Value<string>("name")!,
                    expected,
                    () => DecimalArithmeticAnswer(op, args)));
            }
            RunCases(DecimalArithmeticFile, cases, ((JArray)vectors["cases"]!).Count);
        }

        /// <summary>
        /// The Math kernel's eleven functions, compared by the float32 bits
        /// of the result; any NaN equals any NaN. A case is named by its
        /// function, its index within that function and the file's note.
        /// </summary>
        [Test]
        public void MathAgreesWithNeoMathKernel()
        {
            JObject vectors = ReadJson(MathFile);
            Assert.AreEqual("neo-runtime-math-vectors", vectors.Value<string>("format"), $"{MathFile} format");
            var functions = (JObject)vectors["functions"]!;
            var names = new List<string>();
            foreach (JProperty function in functions.Properties())
            {
                names.Add(function.Name);
            }
            CollectionAssert.AreEquivalent(MathFunctions, names, $"{MathFile} holds exactly the eleven kernel functions");

            var cases = new List<VectorCase>();
            int count = 0;
            foreach (JProperty function in functions.Properties())
            {
                Func<double[], double> kernel = MathKernel(function.Name);
                var vectorsOfFunction = (JArray)function.Value;
                count += vectorsOfFunction.Count;
                for (int index = 0; index < vectorsOfFunction.Count; index++)
                {
                    var vector = (JObject)vectorsOfFunction[index];
                    JArray inputs = (JArray)vector["in"]!;
                    var arguments = new double[inputs.Count];
                    for (int argument = 0; argument < inputs.Count; argument++)
                    {
                        arguments[argument] = Float32(inputs[argument].Value<string>()!);
                    }
                    cases.Add(new VectorCase(
                        $"{function.Name} {index}: {vector.Value<string>("note")}",
                        NormalizedBits(vector.Value<string>("out")!),
                        () => Float32Bits((float)kernel(arguments))));
                }
            }
            RunCases(MathFile, cases, count);
        }

        /// <summary>
        /// The <see cref="NeoRandom"/> stream: <c>new NeoRandom(seed)</c>,
        /// then <c>Value()</c> and both <c>Range</c> overloads in the file's
        /// order. An identity case reads <c>Seed</c> inside
        /// <c>EnterIdentity</c>, then draws there.
        /// </summary>
        [Test]
        public void RandomAgreesWithNeoRandom()
        {
            JObject vectors = ReadVectors(RandomFile, "neo-vectors/random/1");
            var cases = new List<VectorCase>();
            foreach (JObject testCase in (JArray)vectors["cases"]!)
            {
                var calls = (JArray)testCase["calls"]!;
                var expected = new List<string>();
                string? identity = testCase.Value<string>("identity");
                if (identity is not null)
                {
                    expected.Add("seed " + Text(testCase["contentSeed"]!));
                }
                foreach (JObject call in calls)
                {
                    string kind = call.Value<string>("call")!;
                    expected.Add(kind == "rangeInt" ? Text(call["result"]!) : call.Value<string>("result")!);
                }
                long seed = identity is null ? testCase.Value<long>("seed") : 0;
                cases.Add(new VectorCase(
                    testCase.Value<string>("name")!,
                    string.Join(", ", expected),
                    () => RandomAnswer(seed, identity, calls)));
            }
            RunCases(RandomFile, cases, ((JArray)vectors["cases"]!).Count);
        }

        /// <summary>
        /// When Set entries are equal: <see cref="NeoSetEntryKey.Of"/> on both
        /// values, <c>same</c> meaning equal keys. A tuple's kind is a list;
        /// its key needs a client graph holding both tuples. The file holds no
        /// Class entry (a class entry's key is its value id, which the
        /// contract's rule does not take).
        /// </summary>
        [Test]
        public void SetKeysAgreeWithNeoSetEntryKey()
        {
            JObject vectors = ReadVectors(SetKeysFile, "neo-vectors/set-keys/1");
            var cases = new List<VectorCase>();
            foreach (JObject testCase in (JArray)vectors["cases"]!)
            {
                JToken kind = testCase["kind"]!;
                JToken a = testCase["a"]!;
                JToken b = testCase["b"]!;
                cases.Add(new VectorCase(
                    testCase.Value<string>("name")!,
                    testCase.Value<bool>("same") ? "same" : "different",
                    () => SetKeysAnswer(kind, a, b)));
            }
            RunCases(SetKeysFile, cases, ((JArray)vectors["cases"]!).Count);
        }

        // ------------------------------------------------------------------
        // The comparison every file shares.
        // ------------------------------------------------------------------

        private readonly struct VectorCase
        {
            public readonly string Name;
            public readonly string Expected;
            public readonly Func<string> Actual;

            /// <summary>
            /// Why the case cannot run as the file writes it (a program case
            /// without IR, say): it fails by name whatever differences.json
            /// lists, and is not counted as run.
            /// </summary>
            public readonly string? Refusal;

            /// <summary>
            /// False for a case the test adds beside the file's own, such as a
            /// name only the SDK's table holds: it runs and may be a listed
            /// difference, but is not one of the file's cases.
            /// </summary>
            public readonly bool InFile;

            public VectorCase(string name, string expected, Func<string> actual, bool inFile = true)
            {
                Name = name;
                Expected = expected;
                Actual = actual;
                Refusal = null;
                InFile = inFile;
            }

            public VectorCase(string name, string refusal)
            {
                Name = name;
                Expected = "";
                Actual = () => throw new InvalidOperationException(refusal);
                Refusal = refusal;
                InFile = true;
            }
        }

        /// <summary>
        /// Runs a file's cases. <paramref name="counted"/> of the file's
        /// cases have no SDK entry to run against (<paramref name="countedAs"/>
        /// says which); they are counted, not run, so the cases run and those
        /// counted make up the file. The SDK's answer to each case
        /// <paramref name="reported"/> names is written to the test's output
        /// whether or not it agrees; a name the file lacks fails.
        /// </summary>
        private static void RunCases(string file, List<VectorCase> cases, int fileCount, int counted = 0, string? countedAs = null, string[]? reported = null)
        {
            Dictionary<string, string> listed = ListedDifferences(file);
            var reports = new HashSet<string>(reported ?? Array.Empty<string>(), StringComparer.Ordinal);
            var failures = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int run = 0;
            int added = 0;
            int differences = 0;
            foreach (VectorCase testCase in cases)
            {
                if (!seen.Add(testCase.Name))
                {
                    failures.Add($"[{testCase.Name}] appears twice in {file}");
                    continue;
                }
                if (testCase.Refusal is not null)
                {
                    failures.Add($"[{testCase.Name}] cannot run: {testCase.Refusal}");
                    continue;
                }
                string actual;
                try
                {
                    actual = testCase.Actual();
                }
                catch (Exception exception)
                {
                    actual = $"throws {exception.GetType().Name}: {exception.Message}";
                }
                if (reports.Contains(testCase.Name))
                {
                    TestContext.WriteLine($"{file} [{testCase.Name}] the SDK answers '{actual}', the file expects '{testCase.Expected}'");
                }
                if (testCase.InFile)
                {
                    run++;
                }
                else
                {
                    added++;
                }
                if (listed.TryGetValue(testCase.Name, out string? recorded))
                {
                    if (actual == testCase.Expected)
                    {
                        failures.Add($"[{testCase.Name}] is listed as a difference but now agrees: '{actual}'");
                    }
                    else if (actual != recorded)
                    {
                        failures.Add($"[{testCase.Name}] the SDK answers '{actual}', differences.json records '{recorded}', the file expects '{testCase.Expected}'");
                    }
                    else
                    {
                        differences++;
                    }
                }
                else if (actual != testCase.Expected)
                {
                    failures.Add($"[{testCase.Name}] expected '{testCase.Expected}', the SDK answers '{actual}'");
                }
            }
            foreach (string name in listed.Keys)
            {
                if (!seen.Contains(name))
                {
                    failures.Add($"[{name}] is listed in differences.json but {file} has no such case");
                }
            }
            foreach (string name in reports)
            {
                if (!seen.Contains(name))
                {
                    failures.Add($"[{name}] is to be reported but {file} has no such case");
                }
            }

            string summary = $"{file}: {run} cases run, {fileCount} in the file";
            if (counted > 0)
            {
                summary += $", {counted} {countedAs} counted, not run";
            }
            if (added > 0)
            {
                summary += $", {added} names only the SDK holds checked";
            }
            summary += $", {differences} listed as differences";
            TestContext.Progress.WriteLine(summary);
            TestContext.WriteLine(summary);
            if (run + counted != fileCount)
            {
                failures.Add(counted > 0
                    ? $"{file}: {run} of its {fileCount} cases ran and {counted} were counted"
                    : $"{file}: {run} of its {fileCount} cases ran");
            }
            if (failures.Count > 0)
            {
                Assert.Fail($"{summary}\n{failures.Count} failure(s):\n" + string.Join("\n", failures));
            }
        }

        private static Dictionary<string, string> ListedDifferences(string file)
        {
            var listed = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (JObject entry in (JArray)ReadJson(DifferencesFile)["differences"]!)
            {
                if (entry.Value<string>("file") != file)
                {
                    continue;
                }
                string name = entry.Value<string>("case")!;
                if (listed.ContainsKey(name))
                {
                    Assert.Fail($"differences.json lists [{name}] of {file} twice");
                }
                listed.Add(name, entry.Value<string>("sdk")!);
            }
            return listed;
        }

        // ------------------------------------------------------------------
        // Each rule's SDK answer, written as the file writes its answers.
        // ------------------------------------------------------------------

        private static string DecimalTextAnswer(NeoDecimalValues.Violation violation)
        {
            return violation switch
            {
                NeoDecimalValues.Violation.None => "ok",
                NeoDecimalValues.Violation.NonCanonical => "syntax",
                NeoDecimalValues.Violation.ScaleTooLarge => "scale",
                NeoDecimalValues.Violation.TooManySignificantDigits => "digits",
                _ => throw new InvalidOperationException($"Unknown violation {violation}"),
            };
        }

        private static string DecimalArithmeticAnswer(string op, JArray args)
        {
            try
            {
                return "result " + DecimalOperation(op, args);
            }
            catch (DecimalOverflowException)
            {
                return "error overflow";
            }
            catch (DecimalDivisionByZeroException)
            {
                return "error division-by-zero";
            }
            catch (DecimalDigitsRangeException)
            {
                return "error digits-range";
            }
            catch (ArgumentException)
            {
                return "error operand";
            }
        }

        private static string DecimalOperation(string op, JArray args)
        {
            string First() => args[0].Value<string>()!;
            string Second() => args[1].Value<string>()!;
            switch (op)
            {
                case "add":
                    return NeoDecimalMath.Add(First(), Second());
                case "subtract":
                    return NeoDecimalMath.Subtract(First(), Second());
                case "multiply":
                    return NeoDecimalMath.Multiply(First(), Second());
                case "compare":
                    return NeoDecimalMath.Compare(First(), Second()).ToString(CultureInfo.InvariantCulture);
                case "round":
                    return NeoDecimalMath.Round(First(), args[1].Value<int>());
                case "divide":
                    return NeoDecimalMath.Divide(First(), Second(), args[2].Value<int>());
                case "floor":
                    return NeoDecimalMath.Floor(First());
                case "ceiling":
                    return NeoDecimalMath.Ceiling(First());
                case "truncate":
                    return NeoDecimalMath.Truncate(First());
                case "abs":
                    return NeoDecimalMath.Abs(First());
                case "min":
                    return NeoDecimalMath.Min(First(), Second());
                case "max":
                    return NeoDecimalMath.Max(First(), Second());
                case "toDecimal":
                    return NeoDecimalMath.FromFloat(Float64(First()), args[1].Value<int>());
                case "toFloat":
                    return Float32Bits((float)NeoDecimalMath.ToFloat(First()));
                default:
                    throw new InvalidOperationException($"No NeoDecimalMath operation for '{op}'");
            }
        }

        private static Func<double[], double> MathKernel(string name)
        {
            return name switch
            {
                "pow" => x => NeoMathKernel.Pow(x[0], x[1]),
                "exp" => x => NeoMathKernel.Exp(x[0]),
                "log" => x => NeoMathKernel.Log(x[0]),
                "log10" => x => NeoMathKernel.Log10(x[0]),
                "sin" => x => NeoMathKernel.Sin(x[0]),
                "cos" => x => NeoMathKernel.Cos(x[0]),
                "tan" => x => NeoMathKernel.Tan(x[0]),
                "asin" => x => NeoMathKernel.Asin(x[0]),
                "acos" => x => NeoMathKernel.Acos(x[0]),
                "atan" => x => NeoMathKernel.Atan(x[0]),
                // The file's inputs are (y, x), the order the kernel's
                // FDLIBM atan2 takes them.
                "atan2" => x => NeoMathKernel.Atan2(x[0], x[1]),
                _ => throw new InvalidOperationException($"No NeoMathKernel function for '{name}'"),
            };
        }

        private static string RandomAnswer(long seed, string? identity, JArray calls)
        {
            var answers = new List<string>();
            if (identity is null)
            {
                Draw(new NeoRandom(seed), calls, answers);
            }
            else
            {
                var random = new NeoRandom(0d);
                using (random.EnterIdentity(identity))
                {
                    answers.Add("seed " + random.Seed.ToString("R", CultureInfo.InvariantCulture));
                    Draw(random, calls, answers);
                }
            }
            return string.Join(", ", answers);
        }

        private static void Draw(NeoRandom random, JArray calls, List<string> answers)
        {
            foreach (JObject call in calls)
            {
                string kind = call.Value<string>("call")!;
                var args = call["args"] as JArray;
                switch (kind)
                {
                    case "value":
                        answers.Add(Float32Bits(random.Value()));
                        break;
                    case "rangeInt":
                        answers.Add(random.Range(args![0].Value<int>(), args[1].Value<int>()).ToString(CultureInfo.InvariantCulture));
                        break;
                    case "rangeFloat":
                        answers.Add(Float32Bits(random.Range(Float32(args![0].Value<string>()!), Float32(args[1].Value<string>()!))));
                        break;
                    default:
                        throw new InvalidOperationException($"No NeoRandom call for '{kind}'");
                }
            }
        }

        private static string SetKeysAnswer(JToken kind, JToken a, JToken b)
        {
            if (kind is JArray elements)
            {
                using NeoClient client = TupleClient(elements, (JArray)a, (JArray)b);
                string keyA = TupleKey(client, "tuple-a");
                string keyB = TupleKey(client, "tuple-b");
                return keyA == keyB ? "same" : "different";
            }
            string name = kind.Value<string>()!;
            JsonMember member = EntryMember(name, "entry");
            string first = NeoSetEntryKey.Of(member, Row(name, "a", a));
            string second = NeoSetEntryKey.Of(member, Row(name, "b", b));
            return first == second ? "same" : "different";
        }

        // A case's answer is computed inside RunCases's catch, so a missing
        // member or row throws rather than asserting.
        private static string TupleKey(NeoClient client, string memberId)
        {
            if (!client.TryGetMember(memberId, out TupleMember? member))
            {
                throw new InvalidOperationException($"The client holds no tuple member '{memberId}'");
            }
            if (!client.TryGetValue(memberId + "-value", out MemberValue? row))
            {
                throw new InvalidOperationException($"The client holds no row '{memberId}-value'");
            }
            return NeoSetEntryKey.Of(member, row, client);
        }

        // ------------------------------------------------------------------
        // Members and rows built from the file's kind names.
        // ------------------------------------------------------------------

        private const string ProjectId = "project-neo-vectors";

        private static JsonMember EntryMember(string kind, string id)
        {
            var member = new JObject
            {
                ["id"] = id,
                ["projectId"] = ProjectId,
                ["name"] = "Entry",
                ["kind"] = (int)System.Enum.Parse<MemberKind>(kind),
            };
            if (kind == nameof(MemberKind.String))
            {
                member["format"] = (int)NeoStringFormatKind.Plain;
            }
            if (kind == nameof(MemberKind.Enum))
            {
                member["enumId"] = "enum-entry";
            }
            return JsonConvert.DeserializeObject<JsonMember>(member.ToString())!;
        }

        private static MemberValue Row(string kind, string id, JToken value)
        {
            switch (kind)
            {
                case nameof(MemberKind.Bool):
                    return new BoolMemberValue { id = id, value = value.Value<bool>() };
                case nameof(MemberKind.Int):
                    return new NumberMemberValue { id = id, value = value.Value<long>() };
                case nameof(MemberKind.Float):
                    return new NumberMemberValue { id = id, value = Float32(value.Value<string>()!) };
                case nameof(MemberKind.Decimal):
                case nameof(MemberKind.String):
                    return new StringMemberValue { id = id, value = value.Value<string>() };
                case nameof(MemberKind.Vector2):
                    return new Vector2MemberValue
                    {
                        id = id,
                        value = new NeoVector2Value
                        {
                            x = Float32(value.Value<string>("x")!),
                            y = Float32(value.Value<string>("y")!),
                        },
                    };
                case nameof(MemberKind.Vector2Int):
                    return new Vector2MemberValue
                    {
                        id = id,
                        value = new NeoVector2Value
                        {
                            x = value.Value<long>("x"),
                            y = value.Value<long>("y"),
                        },
                    };
                case nameof(MemberKind.Vector3):
                    return new Vector3MemberValue
                    {
                        id = id,
                        value = new NeoVector3Value
                        {
                            x = Float32(value.Value<string>("x")!),
                            y = Float32(value.Value<string>("y")!),
                            z = Float32(value.Value<string>("z")!),
                        },
                    };
                case nameof(MemberKind.Vector3Int):
                    return new Vector3MemberValue
                    {
                        id = id,
                        value = new NeoVector3Value
                        {
                            x = value.Value<long>("x"),
                            y = value.Value<long>("y"),
                            z = value.Value<long>("z"),
                        },
                    };
                case nameof(MemberKind.Color):
                    return new ColorMemberValue
                    {
                        id = id,
                        value = new NeoColorValue
                        {
                            r = Float32(value.Value<string>("r")!),
                            g = Float32(value.Value<string>("g")!),
                            b = Float32(value.Value<string>("b")!),
                            a = Float32(value.Value<string>("a")!),
                        },
                    };
                case nameof(MemberKind.Audio):
                    return new FileMemberValue
                    {
                        id = id,
                        value = new FileValue { fileId = value.Value<string>("fileId")! },
                    };
                case nameof(MemberKind.Enum):
                    return new ArrayMemberValue { id = id, value = value.ToObject<string[]>() };
                case nameof(MemberKind.Sprite):
                    return new SpriteMemberValue
                    {
                        id = id,
                        value = new SpriteValue
                        {
                            fileId = value.Value<string>("fileId")!,
                            sliceIndex = value.Value<int>("sliceIndex"),
                        },
                    };
                default:
                    throw new InvalidOperationException($"No stored row for a {kind} entry");
            }
        }

        /// <summary>
        /// A client whose asset root holds two tuples, <c>A</c> and
        /// <c>B</c>, of the given element kinds, so <see cref="NeoSetEntryKey"/>
        /// resolves each tuple's element members and child rows.
        /// </summary>
        private static NeoClient TupleClient(JArray kinds, JArray a, JArray b)
        {
            ProjectData data = RootData(out NeoSchemaClass rootClass);
            AddTuple(data, rootClass, "A", "tuple-a", kinds, a);
            AddTuple(data, rootClass, "B", "tuple-b", kinds, b);
            return NeoTestSaveStack.ClientFromSchema(data.WithUserRoot());
        }

        /// <summary>
        /// A project of only its asset, save and session roots, each an
        /// empty object of <paramref name="rootClass"/>.
        /// </summary>
        private static ProjectData RootData(out NeoSchemaClass rootClass)
        {
            rootClass = new NeoSchemaClass
            {
                id = "class-root",
                projectId = ProjectId,
                name = "Root",
                schema = new Dictionary<string, string>(),
            };
            return new ProjectData
            {
                project = new Project
                {
                    id = ProjectId,
                    _id = ProjectId,
                    name = "Neo vectors",
                    rootAssetsMemberId = "root-assets",
                    rootSaveFileMemberId = "root-save",
                    rootSessionMemberId = "root-session",
                },
                members = new Dictionary<string, JsonMember>
                {
                    ["root-assets"] = RootMember("root-assets", "root-assets-value", rootClass.id),
                    ["root-save"] = RootMember("root-save", "root-save-value", rootClass.id),
                    ["root-session"] = RootMember("root-session", "root-session-value", rootClass.id),
                },
                values = new Dictionary<string, MemberValue>
                {
                    ["root-assets-value"] = ObjectValue("root-assets-value", rootClass.id),
                    ["root-save-value"] = ObjectValue("root-save-value", rootClass.id),
                    ["root-session-value"] = ObjectValue("root-session-value", rootClass.id),
                },
                classes = new Dictionary<string, NeoSchemaClass>
                {
                    [rootClass.id] = rootClass,
                },
                enums = new Dictionary<string, NeoCompose.Runtime.Json.Enum>(),
            };
        }

        private static void AddTuple(ProjectData data, NeoSchemaClass rootClass, string field, string memberId, JArray kinds, JArray values)
        {
            if (kinds.Count != values.Count)
            {
                throw new InvalidOperationException($"Tuple {field} has {values.Count} values for {kinds.Count} element kinds");
            }
            var elementIds = new string[kinds.Count];
            var valueIds = new string[kinds.Count];
            for (int index = 0; index < kinds.Count; index++)
            {
                string kind = kinds[index].Value<string>()!;
                elementIds[index] = $"{memberId}-{index}";
                valueIds[index] = $"{memberId}-{index}-value";
                JsonMember element = EntryMember(kind, elementIds[index]);
                element.name = $"Item{index + 1}";
                element.Requirement = NeoMemberRequirementKind.Required;
                data.members[elementIds[index]] = element;
                data.values[valueIds[index]] = Row(kind, valueIds[index], values[index]);
            }
            rootClass.schema[field] = memberId;
            ((ObjectMemberValue)data.values["root-assets-value"]).value![field] = memberId + "-value";
            data.members[memberId] = new TupleMember
            {
                id = memberId,
                projectId = ProjectId,
                name = field,
                kind = MemberKind.Tuple,
                elementMemberIds = elementIds,
            };
            data.values[memberId + "-value"] = new ArrayMemberValue { id = memberId + "-value", value = valueIds };
        }

        private static ClassMember RootMember(string id, string valueId, string classId)
        {
            return new ClassMember
            {
                id = id,
                projectId = ProjectId,
                name = id,
                kind = MemberKind.Class,
                Requirement = NeoMemberRequirementKind.Required,
                valueId = valueId,
                DeclaredClassId = classId,
            };
        }

        private static ObjectMemberValue ObjectValue(string id, string classId)
        {
            return new ObjectMemberValue
            {
                id = id,
                classId = classId,
                value = new Dictionary<string, string>(),
            };
        }

        // ------------------------------------------------------------------
        // Reading the files.
        // ------------------------------------------------------------------

        /// <summary>
        /// Reads a file with every number and text as the file writes it;
        /// program files read floats as doubles instead, as the SDK reads IR
        /// (a float literal there may be beyond a decimal's range).
        /// </summary>
        private static JObject ReadJson(string file, FloatParseHandling floats = FloatParseHandling.Decimal)
        {
            using var reader = new JsonTextReader(new StreamReader(Path.Combine(VectorRoot, file)))
            {
                DateParseHandling = DateParseHandling.None,
                FloatParseHandling = floats,
            };
            return JObject.Load(reader);
        }

        private static JObject ReadVectors(string file, string format, FloatParseHandling floats = FloatParseHandling.Decimal)
        {
            JObject vectors = ReadJson(file, floats);
            Assert.AreEqual(format, vectors.Value<string>("format"), $"{file} format");
            return vectors;
        }

        private static string Text(JToken token)
        {
            return token.Type == JTokenType.String
                ? token.Value<string>()!
                : token.ToString(Formatting.None);
        }

        private static double Float64(string bits)
        {
            return BitConverter.Int64BitsToDouble(unchecked((long)ulong.Parse(bits, NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
        }

        private static float Float32(string bits)
        {
            return BitConverter.Int32BitsToSingle(unchecked((int)uint.Parse(bits, NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
        }

        private static string Float32Bits(float value)
        {
            if (float.IsNaN(value))
            {
                return NaNBits;
            }
            return unchecked((uint)BitConverter.SingleToInt32Bits(value)).ToString("x8", CultureInfo.InvariantCulture);
        }

        private static string NormalizedBits(string bits)
        {
            return Float32Bits(Float32(bits));
        }

        private static string Sha256(byte[] bytes)
        {
            using SHA256 sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(bytes);
            var text = new System.Text.StringBuilder(hash.Length * 2);
            foreach (byte value in hash)
            {
                text.Append(value.ToString("x2", CultureInfo.InvariantCulture));
            }
            return text.ToString();
        }
    }
}
