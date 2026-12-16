// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime.NeoScript
{
    public static partial class NSGetterEvaluator
    {
        internal static TypeBinding InterfaceReceiverType(object receiver, Context ctx)
        {
            if (receiver is int or long or float or double or decimal)
                throw new NeoScriptPreExecutionValidationError("A numeric interface receiver must retain its primitive kind in a box.");
            return RuntimeTypeOfValue(receiver, null, ctx);
        }

        internal static NeoStaticBinding ResolveStaticBinding(string memberId, TypeInfo? construction, Context ctx)
        {
            TypeBinding? closed = construction is null ? null : RuntimeTypeOf(CloseContextType(construction, ctx));
            return closed?.Bindings is { Count: > 0 } ? ctx.client.ConstructedStaticBinding(memberId, closed) : ctx.client.StaticBinding(memberId);
        }

        private static NeoDelegateValue BindMemberTarget(MemberTargetPointer pointer, NeoScriptScope scope, Context ctx)
        {
            object? receiver = pointer.receiver.IsStatic ? null : EvalCallReceiver(pointer.receiver, scope, ctx);
            var selected = pointer.interfaceMember is null ? null
                : NeoInterfaceDispatch.Of(ctx.client).Resolve(InterfaceReceiverType(receiver!, ctx),
                    InterfaceConstruction(pointer.interfaceMember, ctx), pointer.interfaceMember.memberId, "call", pointer.direct);
            TypeInfo? writtenConstruction = pointer.receiver.staticConstruction ?? pointer.staticConstruction;
            TypeBinding? construction = selected?.StaticConstruction ?? (writtenConstruction is null ? null : RuntimeTypeOf(CloseContextType(writtenConstruction, ctx)));
            return new NeoDelegateValue
            {
                memberId = selected?.MemberId ?? ResolveCallTarget(pointer.callSite ??= new CallFunctionPointer
                {
                    memberId = pointer.memberId,
                    receiver = pointer.receiver,
                    direct = pointer.direct,
                }, receiver, ctx)?.memberId ?? pointer.memberId,
                delegateType = pointer.delegateType is null ? null : RuntimeTypeOf(CloseContextType(pointer.delegateType, ctx)),
                valueId = pointer.receiver.IsStatic ? null : FindRowIdByReference(receiver, ctx)
                    ?? throw new NSGetterRuntimeError("A delegate receiver must have a logical value identity."),
                staticConstruction = construction,
                interfaceConstruction = selected?.InterfaceConstruction,
                typeArguments = RuntimeTypeArguments(pointer.typeArguments, ctx),
            };
        }

        private static TypeBinding[]? RuntimeTypeArguments(TypeInfo[]? types, Context ctx)
        {
            if (types is null)
                return null;
            var closed = new TypeBinding[types.Length];
            for (int i = 0; i < types.Length; i++)
                closed[i] = RuntimeTypeOf(CloseContextType(types[i], ctx));
            return closed;
        }

        internal static TypeBinding InterfaceConstruction(InterfaceMemberRef reference, Context ctx)
        {
            if (reference.closedConstruction is { } known)
                return known;
            return RuntimeTypeAtSite(InterfaceType(reference), ref reference.closedConstruction, ctx);
        }

        private static InterfaceTypeInfo InterfaceType(InterfaceMemberRef reference) => new()
        {
            type = MemberKind.Interface,
            required = true,
            interfaceId = reference.interfaceId,
            typeArguments = reference.arguments,
        };

        /// <summary>
        /// An interface call site's implementation for one receiver type
        /// under one schema resolution. Immutable and published with one
        /// reference write, like <see cref="CallSiteTarget"/>.
        /// </summary>
        internal sealed class InterfaceSiteTarget
        {
            // Bounds a site that sees an unusual number of receiver types.
            internal const int MaxTargets = 8;

            internal readonly object schemaResolution;
            // What chose the implementation: a receiver's runtime type, or
            // the frame's type argument table for a type parameter's static.
            internal readonly object receiver;
            internal readonly NeoInterfaceDispatch.Implementation implementation;
            internal readonly InterfaceSiteTarget? next;
            internal readonly int count;

            internal InterfaceSiteTarget(
                object schemaResolution,
                object receiver,
                NeoInterfaceDispatch.Implementation implementation,
                InterfaceSiteTarget? next)
            {
                this.schemaResolution = schemaResolution;
                this.receiver = receiver;
                this.implementation = implementation;
                this.next = next;
                count = (next?.count ?? 0) + 1;
            }
        }

        internal static NeoInterfaceDispatch.Implementation ResolveInterfaceCall(CallFunctionPointer pointer, object? receiver, Context ctx) =>
            ResolveInterfaceCall(pointer, receiver, ctx, out _);

        /// <param name="type">The receiver's runtime type, which chose the implementation.</param>
        internal static NeoInterfaceDispatch.Implementation ResolveInterfaceCall(CallFunctionPointer pointer, object? receiver, Context ctx,
            out TypeBinding type)
        {
            if (receiver is null)
                throw new NSGetterRuntimeError(NullReferenceMessage, NeoErrorContract.NeoNullReferenceError);
            type = InterfaceReceiverType(receiver, ctx);
            return ResolveInterfaceSite(pointer, ref pointer.interfaceTargets, pointer.interfaceMember!, type, "call", pointer.direct, ctx);
        }

        /// <summary>
        /// The implementation an interface call or read site runs on a
        /// receiver of <paramref name="type"/>, kept on the site so a repeat
        /// resolves nothing.
        /// </summary>
        private static NeoInterfaceDispatch.Implementation ResolveInterfaceSite(
            ISchemaResolutionSite site,
            ref InterfaceSiteTarget? siteTargets,
            InterfaceMemberRef reference,
            TypeBinding type,
            string accessor,
            bool direct,
            Context ctx)
        {
            InterfaceSiteTarget? targets = siteTargets;
            if (targets is not null && !ReferenceEquals(targets.schemaResolution, ctx.client.SchemaResolution))
                targets = null;
            for (InterfaceSiteTarget? target = targets; target is not null; target = target.next)
            {
                if (ReferenceEquals(target.receiver, type) || target.receiver.Equals(type))
                    return target.implementation;
            }
            var implementation = NeoInterfaceDispatch.Of(ctx.client).Resolve(type,
                InterfaceConstruction(reference, ctx), reference.memberId, accessor, direct);
            // A written interface argument closes over the caller's bindings,
            // so the site keeps only an unconstructed interface's answer.
            if (reference.arguments is not { Count: > 0 } && (targets?.count ?? 0) < InterfaceSiteTarget.MaxTargets)
            {
                siteTargets = new InterfaceSiteTarget(ctx.client.SchemaResolution, type, implementation, targets);
                if (targets is null)
                    ctx.client.RememberSchemaResolutionSite(site);
            }
            return implementation;
        }

        private static object? ReadInterfaceProperty(CallGetterPointer pointer, NeoScriptScope scope, Context ctx)
        {
            object? receiver = EvalCallReceiver(pointer.receiver, scope, ctx);
            if (receiver is null)
            {
                if (pointer.optional == true)
                    return null;
                throw new NSGetterRuntimeError(NullReferenceMessage, NeoErrorContract.NeoNullReferenceError);
            }
            var reference = pointer.interfaceMember!;
            if (TryCollectionCall(reference, receiver, Array.Empty<Pointer>(), scope, ctx, out object? value))
                return value;
            var target = ResolveInterfaceSite(pointer, ref pointer.interfaceTargets, reference,
                InterfaceReceiverType(receiver, ctx), "get", pointer.direct, ctx);
            return ReadImplementation(target, receiver, ctx);
        }

        internal static object? ReadImplementation(NeoInterfaceDispatch.Implementation target, object? receiver, Context ctx)
        {
            if (target.PrimitiveMember is not null)
                return InvokePrimitiveImplementation(target, receiver, Array.Empty<object?>(), ctx);
            var member = target.Member(ctx.client);
            if (member is NSPropertyMember property)
                return DispatchNSGetterById(target.MemberId, receiver, ctx, property.getter,
                    staticConstruction: target.StaticConstruction, interfaceConstruction: target.InterfaceConstruction);
            if (target.StaticConstruction is not null || member!.Modifier == NeoMemberModifierKind.Static)
                return ReadStaticMember(target.MemberId, ctx, target.StaticConstruction is null ? null : NeoTypeBindings.ToTypeInfo(target.StaticConstruction));
            // The read is handed its receiver, so the site names none.
            CallGetterPointer site = target.FieldSite ??= new CallGetterPointer
            {
                memberId = target.MemberId,
                receiver = new CallReceiver { kind = CallReceiverKind.Instance },
            };
            string key = FindSchemaPlacementCached(site, ctx)!.schemaKey;
            return ReadDispatchedGetterValue(DispatchSchemaMember(receiver, key, ctx, site, accessorMember: member), site, receiver, ctx);
        }

        private static NeoInterfaceDispatch.Implementation ResolveStaticParameter(TypeParameterStaticPointer pointer, Context ctx, string accessor)
        {
            TypeInfo[]? table = ctx.functionTypeArguments;
            InterfaceSiteTarget? targets = pointer.targets;
            if (targets is not null && !ReferenceEquals(targets.schemaResolution, ctx.client.SchemaResolution))
                targets = null;
            for (InterfaceSiteTarget? target = targets; target is not null; target = target.next)
            {
                if (ReferenceEquals(target.receiver, table))
                    return target.implementation;
            }
            TypeInfo bound = CloseContextType(pointer.typeParameter, ctx);
            if (bound.type == MemberKind.Generic)
                throw new NSGetterRuntimeError($"Type parameter has no binding in this frame for static member '{pointer.interfaceMember.memberId}'.");
            var implementation = NeoInterfaceDispatch.Of(ctx.client).Resolve(RuntimeTypeOf(bound),
                InterfaceConstruction(pointer.interfaceMember, ctx), pointer.interfaceMember.memberId, accessor);
            // A table that closes both types alone chooses the implementation
            // in every frame it binds, so the site keeps that table's answer.
            if (table is not null
                && (targets?.count ?? 0) < InterfaceSiteTarget.MaxTargets
                && !NeoNSFunctionRuntime.ContainsGeneric(NeoFunctionTypeArguments.Bind(pointer.typeParameter, table))
                && !NeoNSFunctionRuntime.ContainsGeneric(NeoFunctionTypeArguments.Bind(InterfaceType(pointer.interfaceMember), table)))
            {
                pointer.targets = new InterfaceSiteTarget(ctx.client.SchemaResolution, table, implementation, targets);
                if (targets is null)
                    ctx.client.RememberSchemaResolutionSite(pointer);
            }
            return implementation;
        }

        private static object? EvalTypeParameterStatic(TypeParameterStaticPointer pointer, NeoScriptScope scope, Context ctx)
        {
            var operation = pointer.operation;
            var target = ResolveStaticParameter(pointer, ctx, operation.kind == "get" ? "get" : "call");
            if (operation.kind == "get")
                return ReadImplementation(target, null, ctx);
            if (operation.kind == "methodGroup")
            {
                var builtIn = NeoPrimitiveBuiltIns.Of(ctx.client).Bind(ctx.client, RuntimeTypeOf(CloseContextType(pointer.typeParameter, ctx)),
                    pointer.interfaceMember.memberId,
                    RuntimeTypeArguments(operation.typeArguments, ctx),
                    operation.delegateType is null ? null : RuntimeTypeOf(CloseContextType(operation.delegateType, ctx)));
                if (builtIn is not null)
                    return CacheMethodGroup(new NeoDelegateValue { builtIn = builtIn }, operation.cache, ctx);
            }
            if (target.PrimitiveMember is not null)
            {
                Pointer[] pointers = operation.args ?? Array.Empty<Pointer>();
                var args = new object?[pointers.Length];
                for (int i = 0; i < args.Length; i++)
                    args[i] = EvalPointer(pointers[i], scope, ctx);
                TypeInfo[]? typeArguments = operation.typeArguments is null ? null : new TypeInfo[operation.typeArguments.Length];
                for (int i = 0; i < (typeArguments?.Length ?? 0); i++)
                    typeArguments![i] = CloseContextType(operation.typeArguments![i], ctx);
                return InvokePrimitiveImplementation(target, null, args, ctx, typeArguments);
            }
            if (operation.kind == "methodGroup")
                return CacheMethodGroup(new NeoDelegateValue
                {
                    memberId = target.MemberId,
                    staticConstruction = target.StaticConstruction,
                    typeArguments = RuntimeTypeArguments(operation.typeArguments, ctx),
                    delegateType = operation.delegateType is null ? null : RuntimeTypeOf(CloseContextType(operation.delegateType, ctx)),
                }, operation.cache, ctx);
            var calls = target.StaticCalls ??= new Dictionary<TypeParameterStaticOperation, CallFunctionPointer>();
            if (!calls.TryGetValue(operation, out CallFunctionPointer? call))
            {
                calls[operation] = call = new CallFunctionPointer
                {
                    memberId = target.MemberId,
                    receiver = new CallReceiver { kind = CallReceiverKind.Static, memberId = target.MemberId },
                    args = operation.args ?? Array.Empty<Pointer>(),
                    typeArguments = operation.typeArguments,
                    staticConstruction = target.StaticConstruction is null ? null : NeoTypeBindings.ToTypeInfo(target.StaticConstruction),
                    callSiteId = operation.callSiteId,
                };
            }
            return EvalFunctionCall(call, scope, ctx);
        }

        /// <summary>
        /// The site a write the runtime makes to <paramref name="property"/>
        /// resolves through. The write is handed its receiver, so the site
        /// names none, and every write of the property shares it.
        /// </summary>
        internal static CallGetterPointer SetterSite(NSPropertyMember property) =>
            property.setterSite ??= new CallGetterPointer
            {
                memberId = property.id,
                receiver = new CallReceiver { kind = CallReceiverKind.Instance },
            };

        internal static void WriteClassProperty(NSPropertyMember property, object receiver, object? value, Context ctx)
        {
            NeoScriptExecutor.ExecuteSetterWrite(ctx.client, SetterSite(property), receiver, property.returnTypeInfo!, value, ctx,
                NeoScriptExecutionOptions.ForImmediate(ctx.client));
        }

        internal static void WriteInterfacePointer(Pointer pointer, object? value, TypeInfo type, NeoScriptScope scope, Context ctx)
        {
            object? receiver = null;
            NeoInterfaceDispatch.Implementation target;
            if (pointer is CallGetterPointer { interfaceMember: { } reference } property)
            {
                receiver = EvalCallReceiver(property.receiver, scope, ctx)
                    ?? throw new NSGetterRuntimeError(NullReferenceMessage, NeoErrorContract.NeoNullReferenceError);
                target = NeoInterfaceDispatch.Of(ctx.client).Resolve(InterfaceReceiverType(receiver, ctx),
                    InterfaceConstruction(reference, ctx), reference.memberId, "set", property.direct);
            }
            else
                target = ResolveStaticParameter((TypeParameterStaticPointer)pointer, ctx, "set");
            WriteImplementation(target, receiver, value, type, scope, ctx);
        }

        internal static void WriteImplementation(NeoInterfaceDispatch.Implementation target, object? receiver,
            object? value, TypeInfo type, NeoScriptScope scope, Context ctx)
        {
            ctx.client.TryGetMember(target.MemberId, out var member);
            if (member is NSPropertyMember implementation)
            {
                if (target.StaticConstruction is not null)
                    ctx.client.EnsureStaticConstruction(target.StaticConstruction);
                var nested = ctx.WithSetterPushed(target.MemberId, receiver);
                nested.staticConstruction = target.StaticConstruction;
                nested.interfaceConstruction = target.InterfaceConstruction;
                NeoScriptExecutor.ExecuteSetter(ctx.client, implementation.setter!, value, nested,
                    NeoScriptExecutionOptions.ForUnityProperty(ctx.client, target.MemberId));
                return;
            }
            if (receiver is not null)
            {
                string rowId = FindRowIdByReference(receiver, ctx)
                    ?? throw new NSGetterRuntimeError("A field implementation needs an attached receiver.");
                NeoScriptExecutor.WriteConstructedClassMember(ctx.client, rowId, FindSchemaPlacementCached(target.MemberId, ctx)!.schemaKey,
                    member!, FindRowOwnershipByReference(receiver, ctx) ?? ctx.valueOwnership, value, ctx);
                return;
            }
            var storage = new StaticMemberPointer { memberId = target.MemberId, staticConstruction = target.StaticConstruction is null ? null : NeoTypeBindings.ToTypeInfo(target.StaticConstruction) };
            NeoScriptExecutor.AssignTarget(ctx.client, new WriteTarget { pointer = storage, typeInfo = type, writability = WritabilityKind.Runtime }, value, scope, ctx);
        }
    }
}
