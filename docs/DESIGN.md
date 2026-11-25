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

## 7. Live canvas (sidebar page "Canvas", second item)

A spatial, living view of agents. Minimal and calm, but clearly alive.

**What is shown:** every run with status running or waiting, plus their whole parent/child trees (finished
members dimmed to 40 % and faded out 30 min after they end). Toggle "Show finished (30 min)" in the canvas toolbar.
Machines form two loose regions (A left, B right) with a faint caption "Laptop A" / "Laptop B"; nothing else on the
background.

**Nodes — form tells the tool at a glance (all neutral glass, no hue coding):**
| Tool | Form | Idle "thinking" motion while running |
|---|---|---|
| Claude (session or subagent) | soft orb (circle) | outline gently morphs like a liquid blob (3 slow sine wobbles, ±3 %), inner light drifts |
| Codex | rounded hexagon | inner facet lines rotate slowly (one turn / 12 s) |
| OpenCode | rounded diamond | a small dot orbits inside the rim (one orbit / 4 s) |
| run-on-worker job | capsule | a soft light sweep runs along it (every 2.4 s) |
| orchestrator | hollow ring | 2–3 satellite dots orbit the ring |
- Fill: glass material (Thin variant, specular highlight top-left). Model tier as density: opus/large models denser
  fill, sonnet/mid models medium, haiku/small models lighter. Codex/OpenCode models map by price tier from prices.json.
- Size by tokens: diameter = clamp(36, 36 + 22·log10(1 + tokens/10 000) · 4, 150) logical px (≈ sqrt-like growth);
  Settings → canvas "Size by: tokens | elapsed time". Grows smoothly (300 ms) as tokens rise.
- Status: running = thinking motion + a slow outer ripple ring every 3 s (alpha 0.18 → 0, scale 1 → 1.35);
  waiting = no motion, sand rim and a gentle 4 s opacity pulse; failed = clay rim, still; done = still, dimmed.
- Label under each node: title (1 line, ellipsis, max 180 px) and a caption "model · 2m 10s · 1.2M"; the elapsed
  time ticks. Labels hide below zoom 0.6.

**Edges (parent → child):** hairline smooth curves (cubic Bézier, black 0.18 / white 0.22). While the child runs,
a small light pulse travels parent → child along the curve every 2 s ("work flowing"); when the child finishes, one
pulse travels child → parent ("result returned"), then the edge settles.
- **Edge node:** an 8 px glass dot at the curve midpoint (hit target 24 px). Click opens the sheet in "Handoff" mode:
  From (parent title) → To (child title), launched at, finished at, duration, the brief the parent sent
  (child.task_excerpt, ≤ 500 chars), the result returned (child.report_excerpt, ≤ 1000 chars), child model and tokens.
  For job → OpenCode links the brief is the job command. Only data already in agents.json is shown.
- Clicking a node opens the normal detail sheet (task, output, tokens, timing, tree, source).

**Layout and interaction:**
- Force-directed layout: parent–child springs (rest length 110 + radii), node repulsion, gentle pull of roots toward
  their machine region, collision by radius. Positions persist per run id (in memory and in settings, last 200), so
  refreshes never reshuffle the canvas; new nodes enter near their parent with a 300 ms scale-in.
- The simulation runs only while settling (stops when kinetic energy < threshold) → idle CPU ≈ 0. All "thinking"
  motions are Composition key-frame animations running in the compositor, not per-frame C#.
- Pan (drag background / arrow keys), zoom (Ctrl + wheel / pinch / Ctrl +/−, 0.4–2.0), "Fit" button, double-click a
  node to centre it. Hover: node lifts 2 % and its edges brighten.
- Keyboard: Tab cycles nodes then edge nodes in tree order; Enter opens; Esc closes the sheet. Every node and edge node
  has an AutomationProperties.Name ("Claude subagent, Verify SAM 3 environment, running, 2 minutes, 330k tokens").
- Toolbar (Thin glass capsule, top-left of canvas): Fit · zoom − / + · Show finished · Size by.
- Empty state: a single faint orb breathing in the centre with "Nothing running" under it.
- Reduce motion (animations off): all motion stops; ripples and pulses hidden; status shown by rim colour only.

### 7.1 Revision 2 (2026-11-25, after review) — overrides the node, toolbar and motion parts above

Feedback: toolbar looks odd; agents can't be told apart at a glance; animations feel gimmicky.

**Toolbar** — one Thin-glass capsule, height 40, every control 32 px tall and vertically centred, 4 px gaps, no
checkbox, no system-blue anywhere:
`[⤢ Fit] [−] [+]  |  [Finished ●]  |  [Size: Tokens ⌄]`
- Fit/zoom: icon-only capsule buttons (Segoe Fluent E9A6 fit, E71F zoom out, E8A3 zoom in) with tooltips + names.
- "Finished" is a capsule ToggleButton: off = transparent with secondary text; on = neutral fill (white 0.55 light /
  white 0.14 dark) with primary text. A thin 1 px divider (alpha 0.10) separates groups.
- "Size" is a capsule DropDownButton showing "Size: Tokens" / "Size: Time".
- Accent (slate) only on keyboard focus rings. Override CheckBox/ToggleButton/ComboBox accent brushes app-wide to the
  slate accent so no control ever shows system blue.

**Node identity — readable at a glance, calm:**
- Each node = crisp glass disc/shape with a **tool glyph centred inside** (Segoe Fluent, 40 % of the node's diameter,
  min 14 px, primary text colour at 0.85): Claude E8BD, Codex E943, OpenCode E756, job E7C4, orchestrator E8B1.
- **Muted tool tint** in the glass (desaturated, low-chroma; legible in both themes; never neon):
  Claude warm sand `#C9A27E` / `#B08A68`, Codex slate `#7F93AD` / `#8FA3BD`, OpenCode sage `#8DA88F` / `#89A58C`,
  job stone `#A39E95` / `#8F8A82`, orchestrator mauve-grey `#A08FA6` / `#9A8AA1`. Applied as the pane tint at
  0.22 light / 0.28 dark over the glass, plus the rim gradient tinted with the same hue at low alpha.
- Shapes stay but simpler and crisper: Claude circle, Codex rounded square (radius 28 % of size), OpenCode rounded
  diamond, job capsule (2:1), orchestrator ring (outlined, 2 px). No morphing outlines.
- **Model badge**: a tiny capsule under the glyph inside nodes ≥ 64 px ("Opus", "Sonnet", "Haiku", "GPT-6.2",
  "Gemini"), caption 10 px, else omitted (the label below still shows the model).
- **Session vs subagent**: root sessions get a 1.5 px solid rim; subagents a 1 px rim and are never larger than
  85 % of their parent's diameter.
- Specular highlight: a soft top gradient only (white 0.35 → 0 over the top 45 %), no white highlight blob.
- **Legend**: bottom-left of the canvas, a single Thin-glass capsule listing the five shapes with glyph + name in
  caption text; collapsible (remembers state).
- Labels: title in Body Semibold 13, caption 11 secondary; a soft backplate (pane tint at 0.6, radius 6, padding
  6×3) so lines never visually cut through text; edges are drawn beneath labels.

**Motion — calmer, fewer things moving:**
- Running: one slow "breathing" halo only — a ring in the tool tint, alpha 0.25 → 0.05 → 0.25 over 3.2 s, scale
  1.00 → 1.06. No morph, no orbiting dots, no inner rotation, no light sweeps, no satellites, no ripples.
- Waiting: static sand rim; halo off.
- Edges: no continuous pulses. While a child runs, the edge is drawn at alpha 0.35 with a faint dash animation
  (dash offset moving slowly, 1 cycle / 4 s); when idle/finished it is a solid hairline at 0.18. One single soft
  pulse child → parent when a child finishes is kept.
- Hover: node scale 1.03 and its edges/labels brighten; nothing else.
- Animations off → no motion at all.

## 8. Acceptance (visual)
Screenshots in light and dark, over a busy and a plain wallpaper: desktop visibly blurred behind the window; edges
of cards visibly refract the backdrop; rims catch light at the top-left; pointer light follows the cursor; text
remains readable; with Transparency effects off everything is solid and still calm.
