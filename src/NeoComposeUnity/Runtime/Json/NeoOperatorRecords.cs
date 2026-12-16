// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
namespace NeoCompose.Runtime.Json
{
    /// <summary>Validates stored operator declarations, containing types and required operator pairs.</summary>
    internal static class NeoOperatorRecords
    {
        private static readonly HashSet<string> Unary = new("op_UnaryPlus op_UnaryNegation op_CheckedUnaryNegation op_LogicalNot op_OnesComplement op_Increment op_CheckedIncrement op_Decrement op_CheckedDecrement op_True op_False".Split(' '));
        private static readonly HashSet<string> Binary = new("op_Addition op_CheckedAddition op_Subtraction op_CheckedSubtraction op_Multiply op_CheckedMultiply op_Division op_CheckedDivision op_Modulus op_BitwiseAnd op_BitwiseOr op_ExclusiveOr op_LeftShift op_RightShift op_UnsignedRightShift op_Equality op_Inequality op_LessThan op_GreaterThan op_LessThanOrEqual op_GreaterThanOrEqual".Split(' '));
        private static readonly Dictionary<string, string> Pairs = new()
        {
            ["op_Equality"] = "op_Inequality",
            ["op_Inequality"] = "op_Equality",
            ["op_LessThan"] = "op_GreaterThan",
            ["op_GreaterThan"] = "op_LessThan",
            ["op_LessThanOrEqual"] = "op_GreaterThanOrEqual",
            ["op_GreaterThanOrEqual"] = "op_LessThanOrEqual",
            ["op_True"] = "op_False",
            ["op_False"] = "op_True",
        };
        private static bool True(JToken? value) => value?.Type == JTokenType.Boolean && value.Value<bool>();
        private static string Text(JToken? value) => value?.Type == JTokenType.String ? value.Value<string>()! : "";
        private static int? Integer(JToken? value) => value?.Type == JTokenType.Integer ? value.Value<int>() : null;
        private static JArray Args(JObject row) => row["argumentTypes"] as JArray ?? new JArray();

        internal static void ValidateMember(JObject row)
        {
            if (row.Property("operator") is null)
                return;
            string? error = null;
            if (row.Property("explicitImplementation") is not null && !ValidExplicit(row["explicitImplementation"]))
                error = "explicitImplementation must name an interface, its arguments and an interface member.";
            else if (!True(row["operator"]))
                error = "operator must be true when present.";
            else if (Integer(row["kind"]) != (int)MemberKind.Function && Integer(row["kind"]) != (int)MemberKind.NSFunction)
                error = "operator is only valid on a function member.";
            else
                error = Shape(row, Text(row["name"]), false);
            if (error is not null)
                throw new JsonSerializationException($"Member \"{Text(row["id"])}\": {error}");
        }

        private static bool ValidExplicit(JToken? token)
        {
            if (token is not JObject value || Text(value["interfaceId"]).Length == 0 || Text(value["interfaceMemberId"]).Length == 0)
                return false;
            foreach (var p in value.Properties())
                if (p.Name is not ("interfaceId" or "interfaceMemberId" or "arguments"))
                    return false;
            if (value.Property("arguments") is null)
                return true;
            if (value["arguments"] is not JObject arguments)
                return false;
            foreach (var p in arguments.Properties())
                if (p.Value is not JObject)
                    return false;
            return true;
        }

        private static string? Shape(JObject row, string name, bool inInterface)
        {
            int arity = Unary.Contains(name) ? 1 : Binary.Contains(name) ? 2 : 0;
            if (arity == 0)
                return $"'{name}' is not an operator metadata name.";
            if (!inInterface && row.Property("extendsMemberId") is not null)
                return "An operator can't override a member.";
            if (!(inInterface ? True(row["static"]) : Integer(row["modifier"]) == (int)NeoMemberModifierKind.Static))
                return "Declare operators as static members.";
            if (row.Property("access") is not null && Integer(row["access"]) != (int)NeoMemberAccessKind.Public && row.Property("explicitImplementation") is null)
                return "Give this operator public access, or implement an interface operator explicitly.";
            if (row["genericParams"] is JArray { Count: > 0 })
                return "An operator can't declare type parameters.";
            var args = Args(row);
            if (args.Count != arity)
                return $"'{name}' takes {arity} parameter(s), not {args.Count}.";
            foreach (var arg in args)
                if (arg is JObject obj && Integer(obj["mode"]) == (int)NeoParameterModeKind.Out)
                    return "Operator operands cannot use the 'out' mode.";
            if (name is "op_True" or "op_False" && !(row["returnTypeInfo"] is JObject result && Integer(result["type"]) == (int)MemberKind.Bool && True(result["required"])))
                return "Return a non-nullable bool from true and false operators.";
            return null;
        }

        internal static void ValidateProject(JObject root)
        {
            var classes = root["classes"] as JObject ?? new JObject();
            var members = root["members"] as JObject ?? new JObject();
            foreach (var property in classes.Properties())
            {
                if (property.Value is not JObject owner)
                    continue;
                var operators = new List<(string Name, JObject Row)>();
                foreach (var entry in (owner["schema"] as JObject ?? new JObject()).Properties())
                    if (members[Text(entry.Value)] is JObject member && True(member["operator"]))
                        operators.Add((Text(member["name"]), member));
                ValidateOwner(owner, operators, false, classes);
            }
            foreach (var property in (root["interfaces"] as JObject ?? new JObject()).Properties())
            {
                if (property.Value is not JObject owner)
                    continue;
                var operators = new List<(string Name, JObject Row)>();
                if (owner["members"] is JObject declarations)
                    foreach (var p in declarations.Properties())
                        if (p.Value is JObject value && True(value["operator"]))
                            operators.Add((NeoCallableSignature.Name(p.Name), value));
                ValidateOwner(owner, operators, true, classes);
            }
        }

        private static void ValidateOwner(JObject owner, List<(string Name, JObject Row)> operators, bool inInterface, JObject classes)
        {
            string id = Text(owner["id"]), ownerName = Text(owner["name"]);
            foreach (var (name, row) in operators)
                if (Shape(row, name, inInterface) is string shape)
                    throw new JsonSerializationException(inInterface
                        ? $"Interface \"{ownerName}\" ({id}) member \"{name}\" ({Text(row["id"])}): {shape}"
                        : $"Member \"{name}\" ({Text(row["id"])}): {shape}");
            if (operators.Count == 0)
                return;
            string prefix = $"{(inInterface ? "Interface" : "Class")} \"{ownerName}\" ({id}) operator";
            var parameters = new List<string>();
            var genericParams = owner["genericParams"] as JArray;
            if (genericParams is not null)
                foreach (var entry in genericParams)
                    if (entry is JObject param)
                        parameters.Add(Text(param["id"]));
            string ownerField = inInterface ? "ownerInterfaceId" : "ownerClassId";
            var selfParameters = new HashSet<string>();
            if (inInterface && genericParams is not null)
                foreach (var param in genericParams)
                {
                    if (param is not JObject || param["constraints"] is not JArray constraints)
                        continue;
                    foreach (var constraint in constraints)
                    {
                        if (constraint is not JObject c || Integer(c["kind"]) != (int)NeoGenericParamConstraintKind.Interface || Text(c["interfaceId"]) != id)
                            continue;
                        if (parameters.TrueForAll(p => c["interfaceArguments"]?[p] is JObject a && Integer(a["kind"]) == (int)TypeBindingKind.Open && Text(a["param"]) == p
                            && Integer(a["owner"]?["type"]) == (int)MemberKind.Interface && Text(a["owner"]?["interfaceId"]) == id))
                        {
                            selfParameters.Add(Text(param["id"]));
                            break;
                        }
                    }
                }
            bool Own(JToken? token)
            {
                if (token is not JObject type)
                    return false;
                if (inInterface && Integer(type["type"]) == (int)MemberKind.Generic && Text(type[ownerField]) == id)
                    return selfParameters.Contains(Text(type["genericParamId"]));
                if (Integer(type["type"]) != (int)(inInterface ? MemberKind.Interface : MemberKind.Class) || Text(type[inInterface ? "interfaceId" : "classId"]) != id)
                    return false;
                if (parameters.Count == 0)
                    return type.Property("typeArguments") is null;
                return type["typeArguments"] is JObject args && args.Count == parameters.Count && parameters.TrueForAll(p => args[p] is JObject a
                    && Integer(a["type"]) == (int)MemberKind.Generic && Text(a[ownerField]) == id && Text(a["genericParamId"]) == p);
            }
            bool Subclass(JToken? returned)
            {
                if (returned is not JObject type || Integer(type["type"]) != (int)MemberKind.Class)
                    return false;
                var seen = new HashSet<string>();
                for (string current = Text(type["classId"]); seen.Add(current) && classes[current] is JObject record; current = Text(record["extendsClassId"]))
                    if (current == id)
                        return true;
                return false;
            }
            var signatures = new HashSet<string>();
            string Signature(string name, JObject row) => name + " " + TypeKey(row["returnTypeInfo"]) + "(" + OperandKey(Args(row)) + ")";
            foreach (var (name, row) in operators)
                if (row.Property("explicitImplementation") is null)
                    signatures.Add(Signature(name, row));
            foreach (var (name, row) in operators)
            {
                var args = Args(row);
                JToken first = args[0];
                JToken? returned = row["returnTypeInfo"];
                string? error = null;
                if (name is "op_Increment" or "op_Decrement" or "op_CheckedIncrement" or "op_CheckedDecrement")
                {
                    if (!Own(first))
                        error = inInterface ? "Use this interface or one of its self-constrained type parameters for the ++ or -- operand." : "Use the declaring class for the ++ or -- operand type.";
                    else if (TypeKey(first) != TypeKey(returned) && !(inInterface ? Own(returned) && !(Integer(first["type"]) == (int)MemberKind.Generic && parameters.Contains(Text(first["genericParamId"]))) : Subclass(returned)))
                        error = inInterface ? "For ++ or --, return the operand's type or a subtype. An interface may instead return its own self-constrained type parameter, unless the operand already uses another type parameter." : "For ++ or --, return the operand's type or a subclass of it.";
                }
                else if (args.Count == 1 && !Own(first))
                    error = inInterface ? "Use this interface or one of its self-constrained type parameters as the unary operand type." : "Use the declaring class as the unary operand type.";
                else if (name is "op_LeftShift" or "op_RightShift" or "op_UnsignedRightShift")
                {
                    if (!Own(first))
                        error = inInterface ? "Use this interface or one of its self-constrained type parameters as the left operand type for a shift." : "Use the declaring class as the left operand type for a shift.";
                }
                else if (args.Count == 2 && !Own(first) && !Own(args[1]))
                    error = inInterface ? "Give at least one binary operand this interface type or one of its self-constrained type parameters." : "Give at least one binary operand the declaring class type.";
                if (error is not null)
                    throw new JsonSerializationException($"{prefix} '{name}': {error}");
                if (row.Property("explicitImplementation") is not null)
                    continue;
                if (Pairs.TryGetValue(name, out var paired) && !signatures.Contains(Signature(paired, row)))
                    throw new JsonSerializationException($"{prefix} '{name}': Add '{paired}' with the same operand and result types.");
                if (name.StartsWith("op_Checked", StringComparison.Ordinal) && !signatures.Contains(Signature("op_" + name.Substring(10), row)))
                    throw new JsonSerializationException($"{prefix} '{name}': Add its unchecked operator with the same operand and result types.");
            }
        }

        // Shape has already checked unary or binary arity.
        private static string OperandKey(JArray args) => args.Count == 1 ? TypeKey(args[0]) : TypeKey(args[0]) + "," + TypeKey(args[1]);

        private static string TypeKey(JToken? token)
        {
            if (token is null)
                return "undefined";
            JToken Clean(JToken value, bool top)
            {
                if (value is JArray array)
                {
                    var clean = new JArray();
                    foreach (var v in array)
                        clean.Add(Clean(v, false));
                    return clean;
                }
                if (value is not JObject obj)
                    return value.DeepClone();
                int? kind = Integer(obj["type"]);
                bool isValue = kind is (int)MemberKind.Bool or (int)MemberKind.Int or (int)MemberKind.Float or (int)MemberKind.Decimal or (int)MemberKind.Enum or (int)MemberKind.Tuple or (int)MemberKind.Vector2 or (int)MemberKind.Vector2Int or (int)MemberKind.Vector3 or (int)MemberKind.Vector3Int or (int)MemberKind.Color;
                var result = new JObject();
                foreach (var p in NeoSemanticJson.SortedProperties(obj))
                {
                    if (p.Name is "listMemberId" or "setMemberId" or "name" or "defaultValue" || top && (p.Name is "mode" or "flow" || p.Name == "required" && !isValue))
                        continue;
                    result[p.Name] = p.Name == "type" && kind == (int)MemberKind.Set ? new JValue((int)MemberKind.Lookup) : Clean(p.Value, false);
                }
                return result;
            }
            return Clean(token, true).ToString(Formatting.None);
        }
    }
}
