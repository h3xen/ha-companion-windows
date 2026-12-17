// SPDX-License-Identifier: AGPL-3.0-only
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace HaCompanion.App.Controls;

/// <summary>
/// The vertical counterpart of <see cref="ResizeGrip"/>: a hit-testable strip with the
/// north-south resize cursor, used on the quick panel's free top or bottom edge to change
/// its height by dragging.
/// </summary>
public sealed class HeightResizeGrip : Grid
{
    public HeightResizeGrip() =>
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
}
