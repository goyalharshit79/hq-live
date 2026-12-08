# HQ Live Public Edition — Design System

Minimal, calm liquid-glass UI built natively on WinUI 3 for Windows x64.

## 1. Principles
- Content first; chrome recedes. One idea per surface, generous space, few borders.
- Glass is physical: blur, subtle lens-edge refraction, specular rim, soft shadow. No saturated gradients, no neon, no glow halos, no emoji.
- Monochrome UI; colour only carries meaning (status dots, muted tool tints on Canvas) and the single muted slate accent (selection, focus, links).
- Calm motion with soft spring easing; respects Windows "Animation effects" and "Transparency effects" settings.

## 2. Window and glass surfaces
- Backdrop: `DesktopAcrylicController` (`DesktopAcrylicKind.Thin`) via custom `LiveAcrylicBackdrop`. Content extends into the title bar with a 32 px drag bar and theme-aware caption buttons.
- Default size: 1280×860 logical (remembered); minimum 720×480.
- Reusable `GlassPane` control (`Regular`, `Thick`, `Thin` variants): Composition backdrop blur + saturation, optional masked lens-edge refraction, top sheen, 1 px specular rim, pointer light (when animations are enabled), and soft drop shadow.
- Accessibility fallback: when Windows Transparency effects are off or in-app **Reduce transparency** is enabled, every `GlassPane` renders as a solid surface (`#F7F7F8` light / `#1E1F22` dark) with the same rim.

## 3. Colour and typography
- Text: primary `#1D1D1F` (light) / `#F5F5F7` (dark); hairline dividers 8% opacity; accent dusty slate `#5B6B82` / `#9AA8BE`.
- Status dots (7 px): running sage `#6F9A78` / `#8DB496`, waiting sand `#B49A6A` / `#CDB68C`, failed clay `#B26B5A` / `#C98A78`, done grey `#9A9AA0` / `#6E6E73`.
- Type: Segoe UI Variable with tabular numerals (`FontNumeralAlignment.Tabular`) for all counters, durations, and costs. Cascadia Mono 12 for IDs and filesystem paths.
- Icons: Segoe Fluent Icons, monochrome.

## 4. Layout
- **Sidebar:** Floating `Thin` glass pane (220 px wide, collapses to a 64 px icon rail below 900 px) with five destinations: **Overview**, **Canvas**, **Agents**, **Projects**, and **Settings** pinned at the bottom.
- **Overview:** Hero running/waiting count, live update timestamp, single-device status pill ("This device"), Claude & Codex quota cards, today's tokens & top project summary tiles, grouped "Running now" list with nested subagents, and collapsible "Finished today" list.
- **Detail sheet:** `Thick` glass overlay (440 px wide) sliding from the right (`Esc` closes). Displays Run metadata, Timing, Token breakdown, Agent tree links, Task excerpt (up to 2,000 chars), Report excerpt (up to 2,000 chars), and Source path actions.
- **Agents:** Capsule search field, four filter flyouts (`Tool`, `Project`, `Status`, `Model`), `Date` range flyout, `Clear` button, and a day-grouped virtualized list (50 runs per page with `Newer`/`Older` paging).
- **Projects:** Responsive card grid (1–3 columns) showing today's tokens, 7-day total, and a per-model 7-day stacked bar with legend.
- **Settings:** Grouped glass cards for Appearance & refresh, Active data folder, Notifications, Token prices JSON editor, and Collector status/diagnostics.
- **Compact pill:** Optional always-on-top 232×44 `Thin` glass capsule showing running count and Claude 5-hour remaining quota.

## 5. Live Canvas
- Displays all active runs (`running`/`waiting`) plus their connected parent/child trees (recently finished members dimmed to 40% and faded out 30 minutes after completion).
- Roots settle around the origin `(0, 0)` with force-directed parent-child springs, inter-tree repulsion, and circle + label collision separation. Node positions persist per run ID (last 200).
- **Toolbar** (top-left `Thin` glass capsule): Fit · Zoom out · Zoom in | Finished toggle | Size by (`Tokens` / `Time`).
- **Node identity** (three supported tools, muted desaturated tints):
  - **Claude:** circle, glyph `\uE8BD`, warm sand tint (`#C9A27E` / `#B08A68`).
  - **Codex:** rounded square, glyph `\uE943`, slate tint (`#7F93AD` / `#8FA3BD`).
  - **OpenCode:** rounded diamond, glyph `\uE756`, sage tint (`#8DA88F` / `#89A58C`).
  - Optional model badge capsule under the glyph when node diameter allows; subagents use a thinner 1 px rim and stay <= 85% of their parent's diameter.
- **Legend** (bottom-left collapsible `Thin` glass capsule): shows the three tool shapes, glyphs, and names.
- **Edges:** Cubic Bézier curves connecting parent and child rims with a midpoint button that opens the Handoff sheet (brief sent, result returned, timing, model, tokens).
- **Motion:** Running nodes show a single slow breathing halo (3.2 s); active edges animate a subtle dash; completed children send one return pulse. When system animations are disabled, all motion stops.
