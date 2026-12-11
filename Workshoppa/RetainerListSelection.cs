using System;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Workshoppa;

internal static class RetainerListSelection
{
    // The RetainerList addon has three header values and up to ten rows of ten values.
    private const int FirstRow = 3;
    private const int RowLength = 10;
    private const int ActiveOffset = 8;
    private const int MaxRows = 10;

    internal static uint? FindIndex(ReadOnlySpan<AtkValue> values, string name, out bool hasEntries)
    {
        hasEntries = false;
        for (uint index = 0; index < MaxRows; index++)
        {
            int row = FirstRow + (int)index * RowLength;
            if (row + ActiveOffset >= values.Length)
                break;

            string? displayedName = ReadName(values[row]);
            if (string.IsNullOrEmpty(displayedName))
                continue;

            hasEntries = true;
            ref readonly var active = ref values[row + ActiveOffset];
            if (active.Type == AtkValueType.Bool && active.Byte != 0 &&
                string.Equals(displayedName, name.Trim(), StringComparison.OrdinalIgnoreCase))
                return index;
        }

        return null;
    }

    internal static List<string> GetNames(ReadOnlySpan<AtkValue> values)
    {
        List<string> names = new();
        for (int index = 0; index < MaxRows; index++)
        {
            int row = FirstRow + index * RowLength;
            if (row + ActiveOffset >= values.Length)
                break;
            if (ReadName(values[row]) is { Length: > 0 } name)
                names.Add(name);
        }

        return names;
    }

    private static string? ReadName(in AtkValue value) =>
        value.Type is AtkValueType.String or AtkValueType.ConstString or AtkValueType.ManagedString or AtkValueType.WideString
            ? value.GetValueAsString()
            : null;

    internal static unsafe void Select(AtkUnitBase* addon, uint index)
    {
        var args = stackalloc AtkValue[]
        {
            new() { Type = AtkValueType.Int, Int = 2 },
            new() { Type = AtkValueType.UInt, UInt = index },
            default,
            default,
        };
        addon->FireCallback(4, args, true);
    }
}
