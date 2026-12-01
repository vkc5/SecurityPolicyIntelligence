# Design system — Security Policy Intelligence

All screens use this design system. New pages must reuse these tokens and components rather than introduce
new colours, spacing values or one-off styles. The implementation is plain CSS custom properties in
`src/SecurityPolicy.Web/wwwroot/css/site.css`, a small progressive-enhancement script in
`wwwroot/js/site.js`, an SVG icon sprite in `wwwroot/images/icons.svg` and Razor partials/helpers. There is no
front-end framework or build step; the stack remains ASP.NET Core MVC with Razor views.

## 1. References and findings

| Reference | How it was inspected | Findings used |
| --- | --- | --- |
| virtuthinko.com | Raw HTML and the three linked stylesheets downloaded with curl (2026-11-29) | `--primary: 350 100% 38%` = `rgb(192 0 32)` = **#C00020**; `--radius: .75rem`; buttons are pills (`border-radius: 9999px`, min-height 2.75rem, padding .625rem 1.25rem, 600 weight, sentence case); cards 1rem/1.5rem radii; fonts **Inter** (body) and **Inter Tight** (display); neutrals `#0f1419` / `#0b0f14` (ink), `#f5f6f8` (surface), `#e3e5e9` (border), `#646b75` (muted), `#fbeaed` (red tint); dark footer with white logo; Lucide-style icon names under `/media/icons/`. |
| VT Performance Portal (`Documents\GitHub\VT-PerformancePortal\frontend`) | Source read only | React/Vite/Tailwind (shadcn). Component code overrides the theme with `BRAND = '#C00020'`, active nav/button gradient `#C00020 → #8a0017`, **charcoal sidebar** `linear-gradient(180deg, #0f1115, #1a1d24)`, `rounded-xl/2xl`, slate neutrals, `StatCard`, `Badge` (success/warning/danger/info/default), `Card`, `PageHeader`, sticky white top bar with blur, avatar initials, Lucide icons, split-screen auth page with dark-red gradient (`#1a0508 → #3a0a14 → #C00020`). |
| VT CV Portal (`Documents\GitHub\VT-CV-Portal`) | Source read only | React/Vite/Tailwind. Same brand red (`red-600/700/800` gradients), gray neutrals, rounded-lg controls, white sticky navbar, split-screen auth page. Contains the official logo SVGs (`Images/VirtuThinko Logo 2*.svg`): red `#c00020` hexagon mark, charcoal `#221f1f` and grey `#565656` wordmark. |

Correction to the earlier summary: both portals' Tailwind/shadcn CSS variables still declare a **blue**
`--primary` (`221 83% 53%`) inherited from the template, but no VirtuThinko component uses it; the brand red is
applied explicitly. This system uses the red from the live website.

Assets: the official logo SVGs were copied into `wwwroot/images/brand/`. The "CAREERS" line of the CV Portal
lockup was removed from every variant (this system is not a careers product) and the wordmark was re-centred
against the hexagon. Colour variants were derived by changing fill colours only: `virtuthinko-logo-on-dark.svg`
(red mark, white wordmark, for the charcoal sidebar) and `virtuthinko-logo-white.svg` (all white, for the red
authentication panel). `virtuthinko-mark.svg` is the red hexagon alone, used by the collapsed sidebar rail. No other
files, code or data were taken from the reference repositories, and they were not modified.

Fonts: Inter/Inter Tight are listed first in the font stacks but are **not downloaded** (the strict CSP allows
only self-hosted assets and no font files were available offline). Browsers fall back to Segoe UI/system-ui,
which have similar metrics. Self-host the OFL-licensed Inter files under `wwwroot/fonts` to match the website
exactly.

## 2. Tokens

| Group | Token | Value | Use |
| --- | --- | --- | --- |
| Brand | `--vt-red` | #C00020 | Primary buttons, active navigation, focus ring, links |
| | `--vt-red-dark` | #8A0017 | Hover, gradient end |
| | `--vt-red-tint` / `--vt-red-soft` | #FBEAED / #F6D3D9 | Icon chips, quick-link hover |
| Neutrals | `--vt-ink` | #0F1419 | Headings, body text, secondary buttons |
| | `--vt-ink-2` | #2B313A | Labels, secondary text |
| | `--vt-muted` | #5B626D | Helper text (6.1:1 on white) |
| | `--vt-subtle` | #8A919C | Decorative only (not for essential text) |
| | `--vt-border` / `--vt-border-strong` | #E3E5E9 / #CDD1D7 | Card and input borders |
| | `--vt-bg` / `--vt-surface` / `--vt-surface-2` | #F5F6F8 / #FFFFFF / #F9FAFB | Page, cards, table headers |
| Sidebar | `--vt-sidebar-from/to` | #0F1115 → #1A1D24 | Charcoal gradient |
| Status | success / warning / danger / info / neutral | text, background, border triplets | Badges, alerts. Every text colour meets WCAG AA (≥ 4.5:1) on its background. |
| Type | `--font-sans`, `--font-display`, `--font-mono` | Inter / Inter Tight / JetBrains Mono stacks | |
| | `--text-xs … --text-3xl` | 12 / 14 / 15 / 18 / 22 / 28 / 34 px | Body is 15 px |
| Spacing | `--space-1 … --space-12` | 4 px base (4, 8, 12, 16, 20, 24, 32, 40, 48) | All margins and padding |
| Shape | `--radius-sm/--radius/--radius-lg/--radius-xl/--radius-pill` | 8 / 12 / 16 / 24 px / 999px | Inputs 12 px (website `--radius`), cards 16 px, dialogs 24 px, buttons pill |
| Depth | `--shadow-sm/--shadow/--shadow-lg/--shadow-brand` | Subtle slate shadows; red glow for active nav | |
| Focus | `--focus-ring` | 3px rgba(192,0,32,.35) | All interactive elements via `:focus-visible` |

Breakpoints follow the references' Tailwind defaults: 640 px (sm), 768 px (md), 1024 px (lg). Below 1024 px the
sidebar collapses into a permanent 76 px icon rail (logo mark, icons, labels shown as flyout tooltips on hover and
keyboard focus). There is deliberately no menu (hamburger) button: navigation is always visible.

## 3. Components

| Component | Markup / helper | Notes |
| --- | --- | --- |
| Authenticated layout | `Views/Shared/_Layout.cshtml` | Charcoal sidebar (sections: Workspace, Administration), sticky top bar, user dropdown, breadcrumbs from `ViewData["Breadcrumbs"]`, flash alerts, footer, shared confirm dialog. Administration links render only for administrators — **the API enforces access regardless**. |
| Public layout | `Views/Shared/_AuthLayout.cshtml` | Split screen: red gradient brand panel (≥ 1024 px) and form card. Used by sign-in, password, invitation, verification and error pages. |
| Page header | `<header class="page-header">` with `.eyebrow`, `h1`, `p`, `.page-actions` | One `h1` per page. |
| Buttons | `.btn` + `.btn-primary` / `.btn-secondary` / `.btn-outline` / `.btn-ghost` / `.btn-danger`, `.btn-sm`, `.btn-block`, `.btn-icon` | Primary = red; destructive actions use `.btn-danger` and a confirmation dialog. |
| Icons | `@Html.Icon("name")` | 24 px Lucide-style sprite, `aria-hidden`; always paired with visible text or an `aria-label`. |
| Forms | `.form-grid` (`.form-grid-2`, `.span-2`), `.form-field`, `.form-label`, `.form-control`, `.form-select`, `.form-hint`, `.field-error`, `.validation-summary-errors`, `.input-group` + `.input-addon` | Validation messages come from MVC model state and API ProblemDetails (`ModelState.AddApiProblem`). |
| Password fields | `_NewPasswordFields` partial | Show/hide toggles (`data-password-toggle`), live policy from the API. |
| Cards / stats | `.card`, `.card-header`, `.card-body`, `.card-footer`, `.stat-card`, `.stat-card--accent`, `.grid-stats`, `.grid-main`, `.grid-2` | Dashboard figures always come from the API (no fabricated numbers). |
| Tables | `.table-wrap` + `.data-table`, `.cell-primary`, `.cell-sub`, `.cell-actions`, `_SortHeader` | Compact rows, uppercase 11 px headers, horizontal scroll on small screens, screen-reader captions. |
| Badges | `@Html.Badge(value, label?)` | Tone derived from the value (Active/Success → success, Pending/Confidential/View → warning, Deactivated/Failure/Restricted → danger, Public/Administrator → info). Text is always visible: colour is never the only signal. |
| Search & filters | `.toolbar`, `.search-field`, `.search-input`, `data-autosubmit` selects | Server-side search, filtering, sorting and paging; filters work without JavaScript via the Apply button. |
| Pagination | `_Pagination` partial with `Request.Pager(page)` | "Showing x–y of n", previous/next, five page links, `aria-current`. |
| Notifications | `_Alerts` partial; `this.Success/Info/Warning/Error(...)`, `this.EmailOutcome(...)` | TempData flash messages with `role=status/alert`, dismissible. Email outcomes state explicitly that SMTP acceptance is not inbox delivery. |
| Confirmation dialogs | `<form data-confirm="…" data-confirm-title="…" data-confirm-action="…">` + `_ConfirmDialog` | Native `<dialog>`; focus is managed by the browser; Escape cancels. Without JavaScript the form submits directly and the server still applies all rules. |
| Loading state | `<form data-loading>` + `data-loading-text` on the submit button | Sets `aria-busy`, shows a spinner, prevents double submission. |
| Empty / error states | `_EmptyState` partial (`EmptyStateModel`), `ServiceUnavailable`, `Status`, `Error`, `AccessDenied` views | Every list has an empty state with a next action. |
| Dropdown | `[data-dropdown]` button + `aria-controls` menu | Closes on outside click and Escape. |
| Processing actions (Phase 3) | `_ProcessingActions` partial (`ProcessingActionsModel`) | Schedule / Retry / Reprocess / Cancel as POST forms with antiforgery and confirmation dialogs; shown only when the API says the action is valid. Used on the processing dashboard, processing details and admin document details. |
| Untrusted text preview (Phase 3) | `<pre class="text-preview" dir="auto">`, `.chunk-list` / `.chunk-card` / `.chunk-head` / `.chunk-meta` / `.chunk-text`, `.block-text` | Extracted document text is HTML-encoded plain text (`pre-wrap`, scrollable, bounded height); `dir="auto"` lets Arabic paragraphs render right-to-left. Never use `Html.Raw` for document content. |
| Status badges (Phase 3 values) | `.Badge(status)`, `UiHelpers.Label(value)` | Completed/Indexed → success; Pending/Processing → info; Requires OCR → warning; Failed → danger; Not scheduled/Cancelled/Not indexed → neutral. |

## 4. Accessibility and quality rules

- Semantic landmarks (`header`, `nav`, `main`, `aside`, `footer`), one `h1`, skip link, labelled forms,
  table captions, `aria-current` on navigation, breadcrumbs and pagination.
- Visible focus ring on every interactive element (`:focus-visible`); dialogs and dropdowns are keyboard operable.
- Text contrast meets WCAG AA; `--vt-subtle` is only for decorative/secondary metadata.
- Motion follows section 6 ("Motion"); `prefers-reduced-motion` disables all of it (animations, ripples, count-up).
- No inline styles or scripts: the Content-Security-Policy (`style-src 'self'; script-src 'self'`) forbids them.
  Add a utility class to `site.css` instead.
- Times are shown in UTC with the "UTC" suffix (`Html.Utc`, `Html.UtcDate`).

## 5. Conventions for future phases

- Use `/Admin/...` (area `Admin`) for administrator pages, the authenticated layout for signed-in pages and
  `_AuthLayout` for anonymous pages.
- Fetch data only through `PortalApiClient`; map API problems to the form with `ModelState.AddApiProblem`.
- Reuse `_DocumentList`, `_VersionTable`, `_Pagination`, `_SortHeader`, `_EmptyState` before creating new partials.
- Icons added in Phase 3: `cpu` (processing), `refresh` (retry/reprocess/refresh), `text` (extracted text).
- Do not hide authorization decisions in the UI only: every action must be authorized by the API.

## 6. Motion

The motion layer lives at the end of `site.css` ("Motion and interaction layer") with a small helper in `site.js`.

| Token | Value | Use |
| --- | --- | --- |
| `--ease-out` | `cubic-bezier(.2, .8, .2, 1)` | Entrances, shadows, colour |
| `--ease-spring` | `cubic-bezier(.34, 1.56, .64, 1)` | Lifts, icon pops, dialogs (slight overshoot) |
| `--dur-fast` / `--dur` / `--dur-slow` | 150 / 250 / 500 ms | Colour / movement / gradients |

- Buttons lift 2 px on hover and press down on click, with a ripple from the click point; primary buttons
  shift their red gradient and show a light sweep.
- Pages enter with a short staggered rise; stat cards, quick links and pagination lift on hover.
- Dropdowns pop in, dialogs spring in over a blurred backdrop, and alerts slide in and fade out when dismissed.
- Dashboard numbers count up on load; table rows show a red accent bar on hover.
- Keep new motion under 600 ms, animate only `transform`, `opacity`, `box-shadow` and colours, and never
  animate layout. `prefers-reduced-motion: reduce` turns everything off (CSS rule plus a `site.js` check).
