// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using UnityEngine;
using UnityEngine.InputSystem;

namespace NeoCompose.Runtime
{
    internal static class NeoInputDevices
    {
#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
#endif
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Register() => NeoClient.CaptureInputSystemDevices = Capture;

        internal static void Capture(List<GameInputDeviceInfo> devices)
        {
            foreach (var device in InputSystem.devices)
            {
                var description = device.description;
                var layout = device.layout ?? "";
                devices.Add(new GameInputDeviceInfo
                {
                    source = "input-system",
                    kind = string.IsNullOrWhiteSpace(description.deviceClass)
                        ? NeoClient.InferInputDeviceKind(layout)
                        : description.deviceClass.ToLowerInvariant(),
                    name = device.name ?? "",
                    displayName = device.displayName ?? "",
                    layout = layout,
                    manufacturer = description.manufacturer ?? "",
                    product = description.product ?? "",
                });
            }
        }
    }
}
