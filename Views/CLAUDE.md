# Views Rules (`.axaml` and `Views/**/*.cs`)

Applies to all Avalonia XAML and code-behind/custom-control C# under `Views/`. Root `AGENTS.md` always applies.

- **Custom rendering (`Views/Avalonia/Controls/*.cs`):** never read `StyledProperty` getters inside `ICustomDrawOperation.Render` (runs on the render thread). Never allocate brushes, pens, or typefaces in `Render` — cache them (enforced by `RenderAllocationGuardTests`).
- **Avalonia, not WPF:** `.axaml`, `IsVisible` (not `Visibility`), prefer compiled bindings (`x:DataType`). Never use `((Type)Prop)` casts inside Binding paths (fails silently → dead commands).
- **Design tokens & 4px grid:** no raw hex colours or magic margins — use `Themes/DesignTokens.axaml` and `DOCS/UI_DESIGN_SYSTEM.md` style classes on the 4px grid (0, 4, 8, 12, 16, 24).
- **No placebo UI & no emoji icons:** every clickable control binds to a real command (`UiWiringGuardTests`). Use `PathIcon` geometries (never emoji); icon-only buttons require `ToolTip.Tip`.
- **Track lists & states:** never use `<DataGrid>` for track lists (`DataGridBanTests`) — use `VirtualGrid` / `VirtualizedTrackCollection`. Every panel needs designed empty, loading, and error states.
- **Windowing & formatting:** never combine `WindowState.FullScreen` with Mica/Acrylic (crashes process; use Maximized + no decorations). Use mono/tabular font and culture-invariant formats for counts/numbers (`CountFormatGuardTests`, `NumberFormatGuardTests`).
