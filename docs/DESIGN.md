# HQ Live — Design system v2: liquid glass, minimal

Supersedes SPEC.md §5.3 (2026-11-25, Harshit's decision). Inspired by Apple's liquid-glass and minimalist
product design, built natively on WinUI 3. Do not use Apple names, logos, SF fonts or icons.

## 1. Principles
- Content first; chrome recedes. One idea per surface, generous space, few borders.
- Glass is physical: blur, a lens-like refracting edge, a specular rim that catches light, a soft shadow.
  The only gradients allowed are neutral white/black light-physics gradients on glass (rim, sheen). No coloured
  gradients, no neon, no glow halos, no saturated colours, no emoji.
- Monochrome UI; colour only carries meaning (status dots) and the single muted accent (selection, focus, links).
- Calm motion with soft spring easing; everything respects the system "Animation effects" and
  "Transparency effects" settings.

## 2. Window
- Backdrop: `DesktopAcrylicController` with `DesktopAcrylicKind.Thin` (custom `SystemBackdrop`), so the desktop shows
  through, blurred. Tint: light `#F5F6F8` TintOpacity 0.10, LuminosityOpacity 0.55; dark `#16171A` TintOpacity 0.22,
  LuminosityOpacity 0.40. Keep `SystemBackdropConfiguration.IsInputActive = true` so glass does not go flat when the
  window loses focus. FallbackColor = the tint at 100 %.
- Content extends into the title bar; no visible title bar. Caption buttons with transparent backgrounds and
  theme-correct glyph colours (hover alpha 0.06 / pressed 0.10). A 32 px drag region across the top of the content area.
- Default 1280×860 logical, remembered; min 720×480.

## 3. Glass material — one reusable control `GlassPane` (ContentControl)
Layers, back to front (all in Composition where possible):
1. **Backdrop blur:** `CompositionBackdropBrush` → Win2D `GaussianBlurEffect` (BlurAmount 24 for Regular, 36 for Thick)
   → `SaturationEffect` 1.15 → tint layer (white 0.36 light / black 0.28 dark for Regular; 0.52 / 0.40 for Thick).
2. **Refraction edge (Win2D):** `DisplacementMapEffect` on the blurred backdrop, driven by a displacement map generated
   at runtime for the pane's rounded-rect size: zero in the interior, a smooth normal-like ramp in a 10 px band along
   the edge, so the backdrop bends inward near the rim like a lens. Amount ≈ 14. Cache maps per (size, radius);
   regenerate on resize with a 100 ms debounce. Fallback (no Win2D effect support, Reduce transparency, or
   Settings → Refraction off): skip this layer.
3. **Top sheen:** vertical gradient in the top 35 %: white 0.10 → 0 (light), white 0.05 → 0 (dark).
4. **Specular rim:** 1 px inner stroke, linear gradient top-left → bottom-right: white 0.75 → 0.15 (light),
   white 0.32 → 0.06 (dark); plus a faint 1 px bottom inner stroke white 0.20 / 0.08 (reflected light).
5. **Pointer light:** a Composition `PointLight` that follows the pointer over the pane (Offset Z ≈ 120,
   LinearAttenuation tuned for ~220 px falloff, intensity low, neutral white) targeting only the rim and sheen visuals,
   so edges brighten softly where the pointer is. Off when animations are off.
6. **Shadow:** `DropShadow` BlurRadius 36, OffsetY 10, black 0.10 (light) / 0.38 (dark).
- Variants: `Regular` (cards, lists), `Thick` (detail sheet, flyouts), `Thin` (sidebar, pill, chips).
- Corner radius: 20 cards/lists, 24 sidebar and sheet, 12 inner rows/controls, capsules fully rounded.
- **Legibility:** text on glass must meet 4.5:1. If Windows "Transparency effects" is off or Settings
  "Reduce transparency" is on, every GlassPane becomes a solid surface (light `#F7F7F8`, dark `#1E1F22`) with the same rim.
- Performance: refraction only on large panes (sidebar, cards, list containers, sheet, pill), never per row.
  Idle CPU ≈ 0; no timers except the 1 s elapsed tick and the breathing dot.

## 4. Colour and type
- Text: primary light `#1D1D1F` / dark `#F5F5F7`; secondary `#6E6E73` / `#A1A1A6`; tertiary `#8E8E93` / `#7C7C80`.
- Hairline dividers inside glass: black 0.08 / white 0.08, inset 16 px from the left.
- Accent (selection, focus ring, links, filled toggles): dusty slate-blue `#5B6B82` / `#9AA8BE`.
- Status dots 7 px: running sage `#6F9A78` / `#8DB496`; waiting sand `#B49A6A` / `#CDB68C`; failed clay `#B26B5A` /
  `#C98A78`; done grey `#9A9AA0` / `#6E6E73`. Running dot "breathes" (opacity 1 → 0.45, 2.4 s, ease in/out).
- Type: Segoe UI Variable. Large title: Display, 34, Semibold, CharacterSpacing −10. Section header: Display 20
  Semibold. Tile number: Display 30 Semibold, tabular. Row title: Text 14 Semibold. Body: Text 14. Caption: Text 12,
  secondary. Numbers always tabular. Cascadia Mono 12 only for ids and paths.
- Icons: Segoe Fluent Icons, monochrome, 16 px in rows, 18 px in the sidebar; tool glyph sits in a 28 px rounded-square
  Thin-glass chip.

## 5. Layout
- **Sidebar:** floating Thin glass pane, inset 12 px from the window edges, width 220, radius 24. Rows: icon + label,
  40 px tall, radius 12; selected row = capsule fill (white 0.55 light / white 0.12 dark) with primary text. Settings
  row pinned at the bottom. Collapses to a 64 px icon rail below 900 px window width.
- **Content:** max width 1180, centred in the remaining space; padding 32; section spacing 32; tile gap 16.
- **Overview:** hero = large title "3 running" (or "Nothing running") + one caption line
  "Live · updated 4 s ago · A ● B ●" (+ "Stale" capsule when > 60 s). Then a row of tiles (auto-wrap, min 200):
  Tokens today (number + Claude / Codex / OpenCode caption + "≈ $39 estimate"), 5-hour limit and Weekly limit
  (thin 4 px ring, 72 px, track alpha 0.10, fill = text primary at 0.8, tick at 60 % with caption
  "Codex takes over at 60 %", Codex % as a caption), Top project. Then "Running now" as ONE grouped glass list
  (rows separated by inset hairlines, subagents indented 24 px with a thin vertical tree line), then "Finished today"
  as a collapsible grouped list.
- **Row:** status dot · tool chip · title (1 line, ellipsis) over caption "project · model · A" · right side elapsed and
  tokens (tabular, secondary). Hover: row fill alpha 0.04 (0.06 dark). Click opens the sheet. Keyboard: Enter opens.
- **Detail sheet:** Thick glass, slides in from the right (spring, 320 ms), inset 12 px, width 440, radius 24. Header:
  title (2 lines max) + close button (glyph E711, 32 px capsule). Grouped key/value lists like system settings:
  Run, Timing, Tokens (right-aligned tabular table + estimate), Agent tree, Task excerpt, Final report excerpt,
  Source file (mono path, Copy, Open folder). Esc closes. Content behind dims by black 0.08.
- **Agents:** capsule glass search field; filter capsules (Tool, Machine, Project, Status, Model, Date) that open Thick
  glass flyouts; one grouped list with sticky day headers ("Today", "Yesterday", "Mon 23 Nov").
- **Projects:** tile grid (min 300). Tile: name, today's tokens as the big number, 7-day total caption, a thin capsule
  bar split by model in grey shades (darkest = largest) with a small legend, then hub State / Next / Due / Blockers
  rows (hidden when empty or "None"), each max 3 lines with tooltip.
- **Today:** grouped lists: Due, Jira, Meeting actions, Mail, Worker jobs. Item = title (link, opens browser) + caption
  metadata + chevron. Timestamps as "25 Nov, 19:50".
- **Settings:** grouped glass lists, label + description left, control right (max 280). Adds: Reduce transparency,
  Refraction (on/off).
- **Compact pill:** Thin glass capsule 232×44, always on top, draggable: breathing dot + "3 running" + "5h 41 %".
- **Empty/first-run states:** centred in a single glass card: glyph, one-line headline, one-line body, one button.

## 6. Motion
- Easing: cubic-bezier(0.2, 0.8, 0.2, 1). Durations: hover 120 ms, tiles 200 ms, sheet 320 ms, page fade 180 ms.
- Tiles lift on hover (scale 1.01, shadow +4 px) — only when animations are on.
- No motion at all when `UISettings.AnimationsEnabled == false` (breathing dot static, no lift, no pointer light).

## 7. Acceptance (visual)
Screenshots in light and dark, over a busy and a plain wallpaper: desktop visibly blurred behind the window; edges
of cards visibly refract the backdrop; rims catch light at the top-left; pointer light follows the cursor; text
remains readable; with Transparency effects off everything is solid and still calm.
