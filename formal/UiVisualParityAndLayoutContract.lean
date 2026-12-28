/-!
# UiVisualParityAndLayoutContract — Canonical UI Visual Parity, 4-epx Fluent 2 Layout Arithmetic & Event Termination

Formally specifies and proves the exact visual-structure, layout-arithmetic, and event-termination
contracts required for 1:1 UI parity between the canonical `main` (`938f271`) design and the
WinUI 3 / Fluent 2 implementation (with zero `sorry`, zero custom axioms, zero `unsafe`, zero `partial`):

1. **Part 1 — Canonical Shell & WinUI 3 / Fluent 2 4-epx Grid Geometry**:
   - `FluentSpacingSpec` & `Fluent4EpxCompliant` (4-epx grid rule `spacing % 4 = 0`:
     `pageMarginH ∈ [24, 36]`, `sectionGap ∈ [16, 24]`, `cardGap ∈ [4, 8]`,
     `cardPad = (16, 12..16)`, `buttonGap = 8`, `footerPad = (24, 16)`).
   - `CanonicalShellSpec` (`main 924×612` min `680×480`, `navPaneWidth = 208`,
     `paneToggleVisible = false` prohibiting stray `☰` hamburger button, `headerHeight = 44`,
     `contentGutterH = 24`, `explorer 1120×720` min `500×340`, `wizard 820×620` min `660×490`,
     `settingsModalWidth = 640`, `dialogBtnMinWidth = 112`, `dialogBtnSingleLineHeight = 32`).
   - Work-area fitting (`fittedSize_within_workArea`, `large_screen_preserves_canonical_size`,
     `content_width_partition`).

2. **Part 2 — Dialog Footer Single-Line Uniform-Height Arithmetic**:
   - Constructive counterexample `stock_equal_third_columns_causes_height_mismatch`: proves WinUI 3
     stock equal-third `ContentDialog` buttons (`(548 - 64) / 3 = 161` DIP) force 2-line wrapping
     (`height = 52`) on the first Japanese button of `[212, 116, 116]` and `[220, 156, 112]` while
     siblings remain 1-line (`height = 32`), causing same-row height mismatch (`52 ≠ 32`).
   - Canonical `layoutDialogFooter` + universal safety theorems `canonical_footer_all_buttons_equal_height`
     and `canonical_footer_never_mixes_multiline_in_row` for arbitrary button lists across all 12 locales.

3. **Part 3 — State → Visual Scene Tree Homomorphic Projection & Wizard Frame Invariance**:
   - `projectVaultsPage` from `VaultsPageState` preserving exact canonical `v1.1.9` block order:
     `PageTitleOnly` → `LicenseOnboardingCard` (`Horizontal3Col` with `Col2 = [RestoreLink, PurchaseAccentButton]`
     when `apiVerified = true`; `StackedRow1Col1` always including `PurchaseAccentButton`, `SetupWizardButton`,
     `RestoreLink`, plus `ImportSisterKeyButton` when `hasSisterKey = true`, when `apiVerified = false`) →
     right-aligned `VaultTopButtons` → `DemoAccountGroup` (single-row header `minHeight ≥ 40`, zero clipping).
   - `projectVaultSettingsPresentation` always returns `ModalWindow 640` (never inline card expansion).
   - Counterexample `buggy_full_rebuild_wizard_causes_outer_teardowns` (`outerTeardowns ≥ 7`) vs
     `wizard_persistent_frame_zero_outer_teardowns` (`outerTeardowns = 0` and invariant frame/footer identity).

4. **Part 4 — Idempotent Unlock State Machine & Explorer Render Termination**:
   - Constructive counterexample `buggy_non_idempotent_connect_loops_forever_before_render`:
     non-idempotent `connect` firing `Changed` on already-connected demo drive causes an infinite
     `Load → Connect → Changed → Load` loop with `rendered = false` at every step `k : Nat`.
   - Well-founded termination (`explorer_fixed_measure_strictly_decreases`,
     `idempotent_connect_terminates_and_renders`): idempotent `connect` strictly decreases
     `explorerMeasure` and reaches quiescent `rendered = true ∧ pendingLoads = 0 ∧ pendingChanged = 0`
     in at most 2 steps from any initial connection state.

5. **Part 5 — Dedicated Explorer Range Selection, 7-View Checkboxes, Tab Selection Isolation & Shortcut Focus Boundary**:
   - `BandSelectionStage` 3-state minimality (`bandSelectionStage_lower_bound_ge_3`).
   - Viewport-clamped marquee rectangle algebra (`band_clamped_within_viewport`), replace vs additive
     selection (`marquee_replace_vs_additive_exact`), mid-drag shrink unselection of non-initial rows
     (`marquee_mid_drag_shrink_unselects_non_initial`), and `< 2 DIP` empty-click clear vs Ctrl-preserve
     (`empty_click_clears_unless_ctrl`).
   - Contiguous `Shift+Click` range selection (`shift_range_contiguous_exact`) and universal ghost-row
     exclusion across every selection operation (`ghost_rows_never_selected`).
   - Cross-tab / cross-account selection isolation (`buggy_global_selection_leaks_across_tabs` vs
     `pane_bound_selection_isolated_and_preserved`).
   - Keyboard shortcut focus boundary (`buggy_text_only_guard_fires_delete_on_tree_focus` vs
     `scoped_list_shortcut_safety`).
-/

namespace AiFactory.Formal.UiVisualParityAndLayoutContract

/-! ## Part 1: Canonical Shell & WinUI 3 / Fluent 2 4-epx Grid Geometry -/

/-- WinUI 3 / Fluent 2 / Windows 11 Settings 4-epx spacing token set. -/
structure FluentSpacingSpec where
  pageMarginH : Nat
  sectionGap  : Nat
  cardGap     : Nat
  cardPadH    : Nat
  cardPadV    : Nat
  buttonGap   : Nat
  footerPadH  : Nat
  footerPadV  : Nat
  deriving DecidableEq, Repr

/-- Strict 4-epx grid compliance predicate (`spacing % 4 = 0` within Fluent 2 ergonomic bounds). -/
def Fluent4EpxCompliant (sp : FluentSpacingSpec) : Prop :=
  sp.pageMarginH % 4 = 0 ∧ 24 ≤ sp.pageMarginH ∧ sp.pageMarginH ≤ 36 ∧
  sp.sectionGap % 4 = 0  ∧ 16 ≤ sp.sectionGap  ∧ sp.sectionGap  ≤ 24 ∧
  sp.cardGap % 4 = 0     ∧  4 ≤ sp.cardGap     ∧ sp.cardGap     ≤  8 ∧
  sp.cardPadH = 16 ∧
  sp.cardPadV % 4 = 0    ∧ 12 ≤ sp.cardPadV    ∧ sp.cardPadV    ≤ 16 ∧
  sp.buttonGap = 8 ∧
  sp.footerPadH = 24 ∧
  sp.footerPadV = 16

/-- Canonical spacing tokens matching `main` (`938f271`) and Fluent 2 4-epx grid. -/
def canonicalFluentSpacing : FluentSpacingSpec :=
  { pageMarginH := 24
    sectionGap  := 16
    cardGap     := 8
    cardPadH    := 16
    cardPadV    := 12
    buttonGap   := 8
    footerPadH  := 24
    footerPadV  := 16 }

/-- Windows 11 Settings Fluent 2 spacing preset (wider page margin & 4 epx tight card stack). -/
def win11SettingsFluentSpacing : FluentSpacingSpec :=
  { pageMarginH := 36
    sectionGap  := 24
    cardGap     := 4
    cardPadH    := 16
    cardPadV    := 16
    buttonGap   := 8
    footerPadH  := 24
    footerPadV  := 16 }

theorem canonicalFluentSpacing_compliant : Fluent4EpxCompliant canonicalFluentSpacing := by
  unfold Fluent4EpxCompliant canonicalFluentSpacing
  dsimp only
  omega

theorem win11SettingsFluentSpacing_compliant : Fluent4EpxCompliant win11SettingsFluentSpacing := by
  unfold Fluent4EpxCompliant win11SettingsFluentSpacing
  dsimp only
  omega

theorem fluent4Epx_sum_preserves_grid (sp : FluentSpacingSpec) (h : Fluent4EpxCompliant sp) :
    (2 * sp.pageMarginH) % 4 = 0 ∧
    (2 * sp.footerPadH) % 4 = 0 ∧
    (sp.sectionGap + sp.cardGap) % 4 = 0 ∧
    (2 * sp.cardPadH) % 4 = 0 ∧
    (2 * sp.cardPadV) % 4 = 0 := by
  unfold Fluent4EpxCompliant at h
  omega

structure WindowSize where
  width  : Nat
  height : Nat
  deriving DecidableEq, Repr

structure WindowSpec where
  wanted : WindowSize
  min    : WindowSize
  deriving DecidableEq, Repr

/-- Canonical window & shell geometry contract derived from `main` (`938f271`). -/
structure CanonicalShellSpec where
  mainWindow          : WindowSpec
  navPaneWidth        : Nat
  paneToggleVisible   : Bool
  headerHeight        : Nat
  contentGutterH      : Nat
  explorerWindow      : WindowSpec
  wizardWindow        : WindowSpec
  settingsModalWidth  : Nat
  dialogBtnMinWidth   : Nat
  dialogBtnLineHeight : Nat
  spacing             : FluentSpacingSpec
  deriving DecidableEq, Repr

def canonicalShellSpec : CanonicalShellSpec :=
  { mainWindow          := { wanted := { width := 924, height := 612 }, min := { width := 680, height := 480 } }
    navPaneWidth        := 208
    paneToggleVisible   := false
    headerHeight        := 44
    contentGutterH      := 24
    explorerWindow      := { wanted := { width := 1120, height := 720 }, min := { width := 500, height := 340 } }
    wizardWindow        := { wanted := { width := 820, height := 620 }, min := { width := 660, height := 490 } }
    settingsModalWidth  := 640
    dialogBtnMinWidth   := 112
    dialogBtnLineHeight := 32
    spacing             := canonicalFluentSpacing }

theorem canonical_shell_spec_4epx_and_no_hamburger :
    canonicalShellSpec.paneToggleVisible = false ∧
    canonicalShellSpec.navPaneWidth % 4 = 0 ∧
    canonicalShellSpec.headerHeight % 4 = 0 ∧
    canonicalShellSpec.contentGutterH % 4 = 0 ∧
    canonicalShellSpec.settingsModalWidth % 4 = 0 ∧
    canonicalShellSpec.dialogBtnMinWidth % 4 = 0 ∧
    canonicalShellSpec.dialogBtnLineHeight % 4 = 0 ∧
    Fluent4EpxCompliant canonicalShellSpec.spacing := by
  refine ⟨rfl, by decide, by decide, by decide, by decide, by decide, by decide, canonicalFluentSpacing_compliant⟩

/-- Window work-area margin constants matching `CryptDriveWindow.ScreenMargin` / `SmallScreenMargin`. -/
def screenMargin : Nat := 16
def smallScreenMargin : Nat := 8

/-- Fits a single window dimension (`wanted`, `minDim`) into a monitor work-area extent `area`,
    matching real C# `CryptDriveWindow.FittedSize` 1:1 (`margin = clamp((area - wanted) / 2, 8, 16)`,
    `minClamped = min minDim area`, `fitted = max minClamped (min wanted (area - 2 * margin))`). -/
def fittedDim (wanted minDim area : Nat) : Nat :=
  let rawMargin := (area - wanted) / 2
  let margin := max smallScreenMargin (min screenMargin rawMargin)
  let minClamped := min minDim area
  max minClamped (min wanted (area - 2 * margin))

/-- Fits `(wantedW, wantedH)` with minimum `(minW, minH)` into monitor work area `(areaW, areaH)`. -/
def fittedSize (wantedW wantedH minW minH areaW areaH : Nat) : WindowSize :=
  { width  := fittedDim wantedW minW areaW
    height := fittedDim wantedH minH areaH }

#guard fittedSize 1120 720 500 340 1366 720 == { width := 1120, height := 704 }
#guard fittedSize 1120 720 500 340 1152 752 == { width := 1120, height := 720 }
#guard fittedSize 924 612 680 480 1280 672 == { width := 924, height := 612 }
#guard fittedSize 924 612 680 480 600 400 == { width := 600, height := 400 }

theorem fittedSize_within_workArea (wantedW wantedH minW minH areaW areaH : Nat) :
    (fittedSize wantedW wantedH minW minH areaW areaH).width ≤ areaW ∧
    (fittedSize wantedW wantedH minW minH areaW areaH).height ≤ areaH := by
  simp only [fittedSize, fittedDim, screenMargin, smallScreenMargin]
  omega

theorem fittedSize_respects_min_when_area_allows
    (wantedW wantedH minW minH areaW areaH : Nat)
    (_hMinW : minW ≤ wantedW) (_hMinH : minH ≤ wantedH)
    (hAreaW : minW ≤ areaW) (hAreaH : minH ≤ areaH) :
    minW ≤ (fittedSize wantedW wantedH minW minH areaW areaH).width ∧
    minH ≤ (fittedSize wantedW wantedH minW minH areaW areaH).height := by
  simp only [fittedSize, fittedDim, screenMargin, smallScreenMargin]
  omega

theorem large_area_preserves_wanted
    (wantedW wantedH minW minH areaW areaH : Nat)
    (hMinW : minW ≤ wantedW) (hMinH : minH ≤ wantedH)
    (hAreaW : wantedW + 2 * screenMargin ≤ areaW) (hAreaH : wantedH + 2 * screenMargin ≤ areaH) :
    fittedSize wantedW wantedH minW minH areaW areaH = { width := wantedW, height := wantedH } := by
  unfold fittedSize fittedDim screenMargin smallScreenMargin at *
  have hw : max (min minW areaW) (min wantedW (areaW - 2 * max 8 (min 16 ((areaW - wantedW) / 2)))) = wantedW := by
    omega
  have hh : max (min minH areaH) (min wantedH (areaH - 2 * max 8 (min 16 ((areaH - wantedH) / 2)))) = wantedH := by
    omega
  simp [hw, hh]

/-- Any desktop monitor with work area at least `1152 × 752` (`1120 + 2*16 × 720 + 2*16`) preserves
    exact canonical dimensions for Main (`924×612`), Dedicated Explorer (`1120×720`), and Setup Wizard (`820×620`). -/
theorem large_screen_preserves_canonical_size (areaW areaH : Nat)
    (hW : 1152 ≤ areaW) (hH : 752 ≤ areaH) :
    fittedSize
      canonicalShellSpec.mainWindow.wanted.width canonicalShellSpec.mainWindow.wanted.height
      canonicalShellSpec.mainWindow.min.width canonicalShellSpec.mainWindow.min.height
      areaW areaH = { width := 924, height := 612 } ∧
    fittedSize
      canonicalShellSpec.explorerWindow.wanted.width canonicalShellSpec.explorerWindow.wanted.height
      canonicalShellSpec.explorerWindow.min.width canonicalShellSpec.explorerWindow.min.height
      areaW areaH = { width := 1120, height := 720 } ∧
    fittedSize
      canonicalShellSpec.wizardWindow.wanted.width canonicalShellSpec.wizardWindow.wanted.height
      canonicalShellSpec.wizardWindow.min.width canonicalShellSpec.wizardWindow.min.height
      areaW areaH = { width := 820, height := 620 } := by
  refine ⟨?_, ?_, ?_⟩
  · exact large_area_preserves_wanted 924 612 680 480 areaW areaH (by omega) (by omega) (by unfold screenMargin; omega) (by unfold screenMargin; omega)
  · exact large_area_preserves_wanted 1120 720 500 340 areaW areaH (by omega) (by omega) (by unfold screenMargin; omega) (by unfold screenMargin; omega)
  · exact large_area_preserves_wanted 820 620 660 490 areaW areaH (by omega) (by omega) (by unfold screenMargin; omega) (by unfold screenMargin; omega)

/-- Width stolen by WinUI 3's default `NavigationView` hamburger toggle (`☰`) if left enabled. -/
def hamburgerToggleReservedWidth (paneToggleVisible : Bool) : Nat :=
  if paneToggleVisible then 48 else 0

/-- Content pane width available to the right of the fixed navigation pane. -/
def contentPaneWidth (windowW navW : Nat) (paneToggleVisible : Bool) : Nat :=
  windowW - navW - hamburgerToggleReservedWidth paneToggleVisible

/-- Usable inner content width after symmetric horizontal gutters (`2 * gutterH`). -/
def contentInnerWidth (windowW navW gutterH : Nat) (paneToggleVisible : Bool) : Nat :=
  contentPaneWidth windowW navW paneToggleVisible - 2 * gutterH

/-- Under `paneToggleVisible = false`, navigation width + content pane (and inner body + symmetric
    4-epx gutters) partition the window width with zero stolen hamburger toggle space. -/
theorem content_width_partition (windowW navW gutterH : Nat)
    (hFit : navW + 2 * gutterH ≤ windowW) :
    hamburgerToggleReservedWidth false = 0 ∧
    navW + contentPaneWidth windowW navW false = windowW ∧
    navW + 2 * gutterH + contentInnerWidth windowW navW gutterH false = windowW := by
  simp only [contentInnerWidth, contentPaneWidth, hamburgerToggleReservedWidth, Bool.false_eq_true, ↓reduceIte, Nat.sub_zero]
  refine ⟨trivial, by omega, by omega⟩

theorem canonical_main_content_partition :
    contentPaneWidth 924 canonicalShellSpec.navPaneWidth canonicalShellSpec.paneToggleVisible = 716 ∧
    contentInnerWidth 924 canonicalShellSpec.navPaneWidth canonicalShellSpec.contentGutterH
      canonicalShellSpec.paneToggleVisible = 668 ∧
    canonicalShellSpec.navPaneWidth + 716 = 924 ∧
    canonicalShellSpec.navPaneWidth + 2 * canonicalShellSpec.contentGutterH + 668 = 924 := by
  decide

/-! ## Part 2: Dialog Footer Single-Line Uniform-Height Layout Arithmetic -/

def dialogBtnMinWidth : Nat := 112
def dialogBtnSingleLineHeight : Nat := 32
def dialogBtnTwoLineHeight : Nat := 52
def dialogBtnGap : Nat := canonicalFluentSpacing.buttonGap               -- 8
def dialogFooterHorizPadding : Nat := 2 * canonicalFluentSpacing.footerPadH -- 48
def dialogMinWidth : Nat := 460
def dialogMaxHorizontalWidth : Nat := 680

/-- Stock WinUI 3 `ContentDialog` width and equal-third slot calculation (`(548 - 64) / 3 = 161`). -/
def stockDialogWidth : Nat := 548
def stockDialogInnerPadding : Nat := 64
def stockEqualThirdSlotWidth : Nat := (stockDialogWidth - stockDialogInnerPadding) / 3

/-- Rendered height of a dialog button: `32` DIP if its label fits in `allocW`, else `52` DIP (2 lines). -/
def buttonRenderedHeight (allocW reqW : Nat) : Nat :=
  if reqW ≤ allocW then dialogBtnSingleLineHeight else dialogBtnTwoLineHeight

structure PlacedButton where
  reqWidth   : Nat
  allocWidth : Nat
  height     : Nat
  row        : Nat
  deriving DecidableEq, Repr

inductive FooterOrientation where
  | horizontalUniform
  | verticalUniform
  deriving DecidableEq, Repr

structure FooterLayout where
  orientation : FooterOrientation
  dialogWidth : Nat
  buttons     : List PlacedButton
  deriving DecidableEq, Repr

/-- Buggy stock WinUI 3 `ContentDialog` 3-equal-column footer layout. -/
def layoutStockEqualThirdFooter (reqWidths : List Nat) : FooterLayout :=
  { orientation := .horizontalUniform
    dialogWidth := stockDialogWidth
    buttons := reqWidths.map fun req =>
      { reqWidth   := req
        allocWidth := stockEqualThirdSlotWidth
        height     := buttonRenderedHeight stockEqualThirdSlotWidth req
        row        := 0 } }

/-- Real Japanese label width triplets from Screenshots 1 & 3:
    - `[212, 116, 116]`: 「設定せずにデモドライブを試す」「アプリを終了」「設定を続ける」
    - `[220, 156, 112]`: 「OK（接続キーの確認へ進む）」「ファイルを選び直す…」「戻る」 -/
def screenshot1DemoPromptReqWidths : List Nat := [212, 116, 116]
def screenshot3WizardConfirmReqWidths : List Nat := [220, 156, 112]

/-- **Constructive Counterexample (Screenshots 1 & 3)**:
    WinUI 3 stock equal-third columns (`161` DIP each) wrap the first button (`212 > 161`,
    `220 > 161`) to 2 lines (`height = 52`) while its same-row siblings stay 1 line (`height = 32`),
    producing an unaligned mixed-height footer row (`52 ≠ 32`). -/
theorem stock_equal_third_columns_causes_height_mismatch :
    stockEqualThirdSlotWidth = 161 ∧
    (let l1 := layoutStockEqualThirdFooter screenshot1DemoPromptReqWidths
     l1.buttons.map (·.height) = [52, 32, 32] ∧
     ∃ b₁ b₂, b₁ ∈ l1.buttons ∧ b₂ ∈ l1.buttons ∧ b₁.row = b₂.row ∧ b₁.height ≠ b₂.height) ∧
    (let l3 := layoutStockEqualThirdFooter screenshot3WizardConfirmReqWidths
     l3.buttons.map (·.height) = [52, 32, 32] ∧
     ∃ b₁ b₂, b₁ ∈ l3.buttons ∧ b₂ ∈ l3.buttons ∧ b₁.row = b₂.row ∧ b₁.height ≠ b₂.height) := by
  refine ⟨by decide, ⟨by decide, ?_⟩, ⟨by decide, ?_⟩⟩
  · refine ⟨{ reqWidth := 212, allocWidth := 161, height := 52, row := 0 },
            { reqWidth := 116, allocWidth := 161, height := 32, row := 0 }, ?_, ?_, rfl, by decide⟩
    · decide
    · decide
  · refine ⟨{ reqWidth := 220, allocWidth := 161, height := 52, row := 0 },
            { reqWidth := 156, allocWidth := 161, height := 32, row := 0 }, ?_, ?_, rfl, by decide⟩
    · decide
    · decide

def effectiveButtonWidth (req : Nat) : Nat :=
  max dialogBtnMinWidth req

def sumNat : List Nat → Nat
  | []      => 0
  | x :: xs => x + sumNat xs

def horizontalGapsWidth (n : Nat) : Nat :=
  if n ≤ 1 then 0 else dialogBtnGap * (n - 1)

/-- Exact horizontal dialog width needed so every button gets `max 112 req_i` with Fluent 2
    `8` DIP gaps and `48` DIP (`2 × 24`) horizontal footer padding. -/
def horizontalNeededDialogWidth (reqWidths : List Nat) : Nat :=
  sumNat (reqWidths.map effectiveButtonWidth) + horizontalGapsWidth reqWidths.length + dialogFooterHorizPadding

def maxNatList : List Nat → Nat
  | []      => 0
  | x :: xs => max x (maxNatList xs)

def placeVerticalButtons (slotW : Nat) (idx : Nat) : List Nat → List PlacedButton
  | [] => []
  | req :: rest =>
    { reqWidth   := req
      allocWidth := slotW
      height     := buttonRenderedHeight slotW req
      row        := idx } :: placeVerticalButtons slotW (idx + 1) rest

/-- Canonical dialog footer layout algorithm:
    - If `neededW ≤ maxHorizontalDialogW`, expands dialog width to `max 460 neededW` and lays out
      all buttons horizontally in 1 row (`HorizontalUniform`) at their exact required width `max 112 req_i`.
    - Otherwise (long multi-language labels exceeding `maxHorizontalDialogW`), switches to full-width
      vertical stacking (`VerticalUniform`) where every button receives uniform full slot width
      covering `maxNatList reqWidths` and single-line height `32` DIP. -/
def layoutDialogFooter (maxHorizontalDialogW : Nat) (reqWidths : List Nat) : FooterLayout :=
  let neededW := horizontalNeededDialogWidth reqWidths
  if neededW ≤ maxHorizontalDialogW then
    { orientation := .horizontalUniform
      dialogWidth := max dialogMinWidth neededW
      buttons := reqWidths.map fun req =>
        let w := effectiveButtonWidth req
        { reqWidth   := req
          allocWidth := w
          height     := buttonRenderedHeight w req
          row        := 0 } }
  else
    let baseSlot := max dialogBtnMinWidth (maxHorizontalDialogW - dialogFooterHorizPadding)
    let slotW := max baseSlot (maxNatList reqWidths)
    let dlgW := max dialogMinWidth (slotW + dialogFooterHorizPadding)
    { orientation := .verticalUniform
      dialogWidth := dlgW
      buttons     := placeVerticalButtons slotW 0 reqWidths }

private theorem le_maxNatList_of_mem {x : Nat} {xs : List Nat} (h : x ∈ xs) :
    x ≤ maxNatList xs := by
  induction xs with
  | nil => cases h
  | cons y ys ih =>
    simp only [maxNatList]
    cases h with
    | head => exact Nat.le_max_left x (maxNatList ys)
    | tail _ hMem => exact Nat.le_trans (ih hMem) (Nat.le_max_right y (maxNatList ys))

private theorem placeVerticalButtons_spec (slotW idx : Nat) (reqs : List Nat)
    (hMin : dialogBtnMinWidth ≤ slotW) (hCover : ∀ r ∈ reqs, r ≤ slotW) :
    ∀ b ∈ placeVerticalButtons slotW idx reqs,
      b.height = dialogBtnSingleLineHeight ∧
      dialogBtnMinWidth ≤ b.allocWidth ∧
      b.reqWidth ≤ b.allocWidth := by
  induction reqs generalizing idx with
  | nil =>
    intro b hMem
    cases hMem
  | cons r rs ih =>
    intro b hMem
    simp only [placeVerticalButtons, List.mem_cons] at hMem
    cases hMem with
    | inl hEq =>
      subst hEq
      have hr : r ≤ slotW := hCover r (by simp)
      refine ⟨?_, hMin, hr⟩
      unfold buttonRenderedHeight
      simp [hr]
    | inr hTail =>
      exact ih (idx + 1) (fun x hx => hCover x (by simp [hx])) b hTail

private theorem placeVerticalButtons_length (slotW idx : Nat) (reqs : List Nat) :
    (placeVerticalButtons slotW idx reqs).length = reqs.length := by
  induction reqs generalizing idx with
  | nil => rfl
  | cons _ _ ih => simp [placeVerticalButtons, ih]

/-- **Universal Equal-Height Theorem**:
    For ANY horizontal dialog cap and ANY list of required button widths (all 12 locales, arbitrary
    label lengths), every button placed by `layoutDialogFooter` has height strictly equal to `32` DIP. -/
theorem canonical_footer_all_buttons_equal_height (maxHorizontalDialogW : Nat) (reqWidths : List Nat) :
    ∀ b ∈ (layoutDialogFooter maxHorizontalDialogW reqWidths).buttons,
      b.height = dialogBtnSingleLineHeight := by
  by_cases hFit : horizontalNeededDialogWidth reqWidths ≤ maxHorizontalDialogW
  · simp only [layoutDialogFooter, hFit, ↓reduceIte]
    intro b hMem
    rw [List.mem_map] at hMem
    obtain ⟨req, _, hEq⟩ := hMem
    subst hEq
    unfold buttonRenderedHeight effectiveButtonWidth
    have hLe : req ≤ max dialogBtnMinWidth req := Nat.le_max_right _ _
    simp [hLe]
  · simp only [layoutDialogFooter, hFit, ↓reduceIte]
    intro b hMem
    have hMin : dialogBtnMinWidth ≤ max (max dialogBtnMinWidth (maxHorizontalDialogW - dialogFooterHorizPadding)) (maxNatList reqWidths) :=
      Nat.le_trans (Nat.le_max_left _ _) (Nat.le_max_left _ _)
    have hCover : ∀ r ∈ reqWidths, r ≤ max (max dialogBtnMinWidth (maxHorizontalDialogW - dialogFooterHorizPadding)) (maxNatList reqWidths) := by
      intro r hr
      exact Nat.le_trans (le_maxNatList_of_mem hr) (Nat.le_max_right _ _)
    exact (placeVerticalButtons_spec _ 0 reqWidths hMin hCover b hMem).1

/-- **Impossibility of Mixed Multi-Line / Single-Line Row Theorem**:
    No button list across any locale can ever produce two buttons in the same row with different
    heights under `layoutDialogFooter`. -/
theorem canonical_footer_never_mixes_multiline_in_row (maxHorizontalDialogW : Nat) (reqWidths : List Nat) :
    ¬ ∃ b₁ b₂,
        b₁ ∈ (layoutDialogFooter maxHorizontalDialogW reqWidths).buttons ∧
        b₂ ∈ (layoutDialogFooter maxHorizontalDialogW reqWidths).buttons ∧
        b₁.row = b₂.row ∧
        b₁.height ≠ b₂.height := by
  intro ⟨b₁, b₂, hb₁, hb₂, _, hNe⟩
  have h1 := canonical_footer_all_buttons_equal_height maxHorizontalDialogW reqWidths b₁ hb₁
  have h2 := canonical_footer_all_buttons_equal_height maxHorizontalDialogW reqWidths b₂ hb₂
  exact hNe (h1.trans h2.symm)

theorem canonical_footer_all_buttons_meet_min_width_and_req (maxHorizontalDialogW : Nat) (reqWidths : List Nat) :
    ∀ b ∈ (layoutDialogFooter maxHorizontalDialogW reqWidths).buttons,
      dialogBtnMinWidth ≤ b.allocWidth ∧ b.reqWidth ≤ b.allocWidth := by
  by_cases hFit : horizontalNeededDialogWidth reqWidths ≤ maxHorizontalDialogW
  · simp only [layoutDialogFooter, hFit, ↓reduceIte]
    intro b hMem
    rw [List.mem_map] at hMem
    obtain ⟨req, _, hEq⟩ := hMem
    subst hEq
    unfold effectiveButtonWidth
    exact ⟨Nat.le_max_left _ _, Nat.le_max_right _ _⟩
  · simp only [layoutDialogFooter, hFit, ↓reduceIte]
    intro b hMem
    have hMin : dialogBtnMinWidth ≤ max (max dialogBtnMinWidth (maxHorizontalDialogW - dialogFooterHorizPadding)) (maxNatList reqWidths) :=
      Nat.le_trans (Nat.le_max_left _ _) (Nat.le_max_left _ _)
    have hCover : ∀ r ∈ reqWidths, r ≤ max (max dialogBtnMinWidth (maxHorizontalDialogW - dialogFooterHorizPadding)) (maxNatList reqWidths) := by
      intro r hr
      exact Nat.le_trans (le_maxNatList_of_mem hr) (Nat.le_max_right _ _)
    have hSpec := placeVerticalButtons_spec _ 0 reqWidths hMin hCover b hMem
    exact ⟨hSpec.2.1, hSpec.2.2⟩

theorem canonical_footer_preserves_button_count (maxHorizontalDialogW : Nat) (reqWidths : List Nat) :
    (layoutDialogFooter maxHorizontalDialogW reqWidths).buttons.length = reqWidths.length := by
  by_cases hFit : horizontalNeededDialogWidth reqWidths ≤ maxHorizontalDialogW
  · simp [layoutDialogFooter, hFit]
  · simp only [layoutDialogFooter, hFit, ↓reduceIte]
    exact placeVerticalButtons_length _ 0 reqWidths

theorem canonical_footer_horizontal_fits_without_overflow (maxHorizontalDialogW : Nat) (reqWidths : List Nat)
    (hFit : horizontalNeededDialogWidth reqWidths ≤ maxHorizontalDialogW) :
    let layout := layoutDialogFooter maxHorizontalDialogW reqWidths
    layout.orientation = .horizontalUniform ∧
    horizontalNeededDialogWidth reqWidths ≤ layout.dialogWidth ∧
    layout.dialogWidth ≤ max dialogMinWidth maxHorizontalDialogW := by
  dsimp only
  simp only [layoutDialogFooter, hFit, ↓reduceIte]
  refine ⟨trivial, ?_, ?_⟩ <;> omega

/-- Concrete verification that `layoutDialogFooter 680` fixes both Screenshot 1 and Screenshot 3
    into single-row `32` DIP uniform buttons (and cleanly switches long multi-language triplets
    to uniform `32` DIP vertical stacking). -/
theorem canonical_footer_fixes_screenshot_1_and_3 :
    let l1 := layoutDialogFooter dialogMaxHorizontalWidth screenshot1DemoPromptReqWidths
    let l3 := layoutDialogFooter dialogMaxHorizontalWidth screenshot3WizardConfirmReqWidths
    let lLong := layoutDialogFooter dialogMaxHorizontalWidth [260, 220, 210]
    l1.orientation = .horizontalUniform ∧ l1.dialogWidth = 508 ∧ l1.buttons.map (·.height) = [32, 32, 32] ∧
    l3.orientation = .horizontalUniform ∧ l3.dialogWidth = 552 ∧ l3.buttons.map (·.height) = [32, 32, 32] ∧
    lLong.orientation = .verticalUniform ∧ lLong.dialogWidth = 680 ∧ lLong.buttons.map (·.height) = [32, 32, 32] := by
  decide

/-! ## Part 3: State → Visual Scene Tree Homomorphic Projection & Wizard Frame Invariance -/

/-- Domain state driving the `Vaults` (`ドライブ`) page visual scene tree. -/
structure VaultsPageState where
  licensed            : Bool
  apiVerified         : Bool
  hasSisterKey        : Bool
  activeAccountGroups : Nat
  deriving DecidableEq, Repr

inductive OnboardingActionKind where
  | restoreLink
  | purchaseAccentButton
  | setupWizardButton
  | importSisterKeyButton
  deriving DecidableEq, Repr

inductive OnboardingCardLayout where
  | horizontal3Col (col0Icon : Bool) (col1TitleAndNotice : Bool) (col2RightAlignedActions : List OnboardingActionKind)
  | stackedRow1Col1 (col0Icon : Bool) (col1TitleAndNotice : Bool) (row1Col1Actions : List OnboardingActionKind)
  deriving DecidableEq, Repr

structure AccountGroupHeaderSpec where
  singleRow       : Bool
  hasChevron      : Bool
  hasCloudIcon    : Bool
  hasTitle        : Bool
  hasRightSummary : Bool
  minHeight       : Nat
  deriving DecidableEq, Repr

/-- Canonical single-row account group header (`[Chevron, CloudIcon, Title] ↔ [Summary]`,
    minimum height `44 ≥ 40` DIP so neither title nor summary ever clips vertically). -/
def canonicalAccountGroupHeader : AccountGroupHeaderSpec :=
  { singleRow       := true
    hasChevron      := true
    hasCloudIcon    := true
    hasTitle        := true
    hasRightSummary := true
    minHeight       := 44 }

inductive VaultsVisualBlock where
  | pageTitleOnly
  | licenseOnboardingCard (layout : OnboardingCardLayout)
  | vaultTopButtons (rightAligned : Bool) (actions : List String)
  | demoAccountGroup (header : AccountGroupHeaderSpec)
  | realAccountGroups (count : Nat) (header : AccountGroupHeaderSpec)
  | signedOutPrompt
  deriving DecidableEq, Repr

/-- Extract the ordered action list from an `OnboardingCardLayout`. -/
def onboardingActionsOf : OnboardingCardLayout → List OnboardingActionKind
  | .horizontal3Col _ _ acts  => acts
  | .stackedRow1Col1 _ _ acts => acts

/-- Canonical `LicenseOnboardingCard` layout matching `v1.1.9` (`CryptDriveWindow.Store.cs`):
    - When `apiVerified = true`: 3-column horizontal (`Col2 = [restoreLink, purchaseAccentButton]`).
    - When `apiVerified = false ∧ hasSisterKey = true`: 2-row card with
      `Row1Col1 = [purchaseAccentButton, importSisterKeyButton, setupWizardButton, restoreLink]`.
    - When `apiVerified = false ∧ hasSisterKey = false`: 2-row card with
      `Row1Col1 = [purchaseAccentButton, setupWizardButton, restoreLink]`.
    Purchase & Restore are ALWAYS directly reachable without gating behind OAuth setup. -/
def projectOnboardingCardLayout (apiVerified hasSisterKey : Bool) : OnboardingCardLayout :=
  if apiVerified then
    .horizontal3Col true true [.restoreLink, .purchaseAccentButton]
  else if hasSisterKey then
    .stackedRow1Col1 true true [.purchaseAccentButton, .importSisterKeyButton, .setupWizardButton, .restoreLink]
  else
    .stackedRow1Col1 true true [.purchaseAccentButton, .setupWizardButton, .restoreLink]

/-- Canonical homomorphic projection from `VaultsPageState` to the ordered visual scene blocks
    of `VaultsPage` (`main` `938f271` structure). -/
def projectVaultsPage (s : VaultsPageState) : List VaultsVisualBlock :=
  if !s.licensed then
    [ .pageTitleOnly
    , .licenseOnboardingCard (projectOnboardingCardLayout s.apiVerified s.hasSisterKey)
    , .vaultTopButtons true ["AddDriveButton"]
    , .demoAccountGroup canonicalAccountGroupHeader
    ]
  else if s.activeAccountGroups == 0 then
    [ .pageTitleOnly
    , .vaultTopButtons true ["AddDriveButton"]
    , .signedOutPrompt
    ]
  else
    [ .pageTitleOnly
    , .vaultTopButtons true ["AddDriveButton"]
    , .realAccountGroups s.activeAccountGroups canonicalAccountGroupHeader
    ]

/-- Presentation mode when clicking "設定" on a drive card. -/
inductive VaultSettingsPresentation where
  | modalWindow (width : Nat)
  | upgradePromptDialog
  | inlineCardExpansion
  deriving DecidableEq, Repr

inductive VaultsInteractionEvent where
  | clickSettings (vaultId : Nat)
  | switchVaultSettings (otherVaultId : Nat)
  | closeSettings
  | toggleAccountGroup
  | refreshPage
  deriving DecidableEq, Repr

structure VaultsInteractionState where
  page              : VaultsPageState
  openSettingsVault : Option Nat
  presentation      : Option VaultSettingsPresentation
  inlineSheetCount  : Nat
  deriving DecidableEq, Repr

def initialVaultsInteraction (p : VaultsPageState) : VaultsInteractionState :=
  { page := p, openSettingsVault := none, presentation := none, inlineSheetCount := 0 }

/-- Canonical Drives page interaction step:
    - Clicking or switching drive settings while licensed opens a dedicated `640` DIP modal window.
    - Clicking demo drive settings while unlicensed opens the contextual upgrade dialog.
    - Neither action ever expands an inline settings sheet inside the drive card (`inlineSheetCount` stays `0`). -/
def stepVaultsInteraction (st : VaultsInteractionState) (ev : VaultsInteractionEvent) : VaultsInteractionState :=
  match ev with
  | .clickSettings vid =>
    if st.page.licensed then
      { st with openSettingsVault := some vid, presentation := some (.modalWindow canonicalShellSpec.settingsModalWidth) }
    else
      { st with openSettingsVault := none, presentation := some .upgradePromptDialog }
  | .switchVaultSettings vid =>
    if st.page.licensed then
      { st with openSettingsVault := some vid, presentation := some (.modalWindow canonicalShellSpec.settingsModalWidth) }
    else
      { st with openSettingsVault := none, presentation := none }
  | .closeSettings =>
    { st with openSettingsVault := none, presentation := none }
  | .toggleAccountGroup | .refreshPage =>
    st

def projectVaultsInteraction (p : VaultsPageState) (events : List VaultsInteractionEvent) : VaultsInteractionState :=
  events.foldl stepVaultsInteraction (initialVaultsInteraction p)

theorem vaults_page_always_starts_with_title_only (s : VaultsPageState) :
    (projectVaultsPage s).head? = some .pageTitleOnly := by
  unfold projectVaultsPage
  cases hL : s.licensed <;> simp
  split <;> rfl

theorem unlicensed_vaults_page_canonical_structure (s : VaultsPageState) (hUnlic : s.licensed = false) :
    projectVaultsPage s =
      [ .pageTitleOnly
      , .licenseOnboardingCard (projectOnboardingCardLayout s.apiVerified s.hasSisterKey)
      , .vaultTopButtons true ["AddDriveButton"]
      , .demoAccountGroup canonicalAccountGroupHeader ] ∧
    canonicalAccountGroupHeader.singleRow = true ∧
    canonicalAccountGroupHeader.minHeight ≥ 40 ∧
    .purchaseAccentButton ∈ onboardingActionsOf (projectOnboardingCardLayout s.apiVerified s.hasSisterKey) ∧
    .restoreLink ∈ onboardingActionsOf (projectOnboardingCardLayout s.apiVerified s.hasSisterKey) ∧
    (s.apiVerified = true →
      projectOnboardingCardLayout s.apiVerified s.hasSisterKey =
        .horizontal3Col true true [.restoreLink, .purchaseAccentButton]) ∧
    (s.apiVerified = false ∧ s.hasSisterKey = false →
      projectOnboardingCardLayout s.apiVerified s.hasSisterKey =
        .stackedRow1Col1 true true [.purchaseAccentButton, .setupWizardButton, .restoreLink]) ∧
    (s.apiVerified = false ∧ s.hasSisterKey = true →
      projectOnboardingCardLayout s.apiVerified s.hasSisterKey =
        .stackedRow1Col1 true true [.purchaseAccentButton, .importSisterKeyButton, .setupWizardButton, .restoreLink]) := by
  refine ⟨by simp [projectVaultsPage, hUnlic], rfl, by decide, ?_, ?_, ?_, ?_, ?_⟩
  · cases hApi : s.apiVerified <;> cases hSis : s.hasSisterKey <;> decide
  · cases hApi : s.apiVerified <;> cases hSis : s.hasSisterKey <;> decide
  · intro hApi
    simp [projectOnboardingCardLayout, hApi]
  · intro ⟨hNoApi, hNoSister⟩
    simp [projectOnboardingCardLayout, hNoApi, hNoSister]
  · intro ⟨hNoApi, hSister⟩
    simp [projectOnboardingCardLayout, hNoApi, hSister]

private def VaultsInteractionInvariant (st : VaultsInteractionState) : Prop :=
  st.inlineSheetCount = 0 ∧
  st.presentation ≠ some .inlineCardExpansion ∧
  (st.page.licensed = true → st.openSettingsVault.isSome →
    st.presentation = some (.modalWindow canonicalShellSpec.settingsModalWidth)) ∧
  (st.page.licensed = false →
    st.openSettingsVault = none ∧ (st.presentation = none ∨ st.presentation = some .upgradePromptDialog))

private theorem stepVaultsInteraction_preserves_invariant (st : VaultsInteractionState)
    (hInv : VaultsInteractionInvariant st) (ev : VaultsInteractionEvent) :
    VaultsInteractionInvariant (stepVaultsInteraction st ev) := by
  rcases hInv with ⟨hZero, hNotInline, hLic, hUnlic⟩
  cases ev with
  | clickSettings vid =>
    cases hL : st.page.licensed <;>
      simp [stepVaultsInteraction, hL, VaultsInteractionInvariant, hZero]
  | switchVaultSettings vid =>
    cases hL : st.page.licensed <;>
      simp [stepVaultsInteraction, hL, VaultsInteractionInvariant, hZero]
  | closeSettings =>
    simp [stepVaultsInteraction, VaultsInteractionInvariant, hZero]
  | toggleAccountGroup =>
    exact ⟨hZero, hNotInline, hLic, hUnlic⟩
  | refreshPage =>
    exact ⟨hZero, hNotInline, hLic, hUnlic⟩

/-- **Drives Interaction Trace Invariant**:
    Over ANY arbitrary sequence of user events on the Drives page (`clickSettings`, `switchVaultSettings`,
    `closeSettings`, `toggleAccountGroup`, `refreshPage`), inline card expansion never occurs
    (`inlineSheetCount = 0 ∧ presentation ≠ some inlineCardExpansion`), licensed settings always present
    as `ModalWindow 640`, and unlicensed sessions never open a real drive settings modal. -/
theorem vaults_interaction_settings_always_modal_and_never_inline
    (p : VaultsPageState) (events : List VaultsInteractionEvent) :
    let final := projectVaultsInteraction p events
    final.inlineSheetCount = 0 ∧
    final.presentation ≠ some .inlineCardExpansion ∧
    (p.licensed = true → final.openSettingsVault.isSome →
      final.presentation = some (.modalWindow 640)) ∧
    (p.licensed = false →
      final.openSettingsVault = none ∧ (final.presentation = none ∨ final.presentation = some .upgradePromptDialog)) := by
  have hStepPage : ∀ (st : VaultsInteractionState) (ev : VaultsInteractionEvent),
      (stepVaultsInteraction st ev).page = st.page := by
    intro st ev
    cases ev with
    | clickSettings _ | switchVaultSettings _ =>
      cases hL : st.page.licensed <;> simp [stepVaultsInteraction, hL]
    | closeSettings | toggleAccountGroup | refreshPage =>
      rfl
  have hFold : ∀ (st : VaultsInteractionState) (evs : List VaultsInteractionEvent),
      VaultsInteractionInvariant st → st.page = p →
      VaultsInteractionInvariant (evs.foldl stepVaultsInteraction st) ∧
      (evs.foldl stepVaultsInteraction st).page = p := by
    intro st evs
    induction evs generalizing st with
    | nil =>
      intro hInv hPage
      exact ⟨hInv, hPage⟩
    | cons ev rest ih =>
      intro hInv hPage
      simp only [List.foldl_cons]
      exact ih (stepVaultsInteraction st ev)
        (stepVaultsInteraction_preserves_invariant st hInv ev)
        ((hStepPage st ev).trans hPage)
  have hInit : VaultsInteractionInvariant (initialVaultsInteraction p) := by
    refine ⟨rfl, ?_, ?_, ?_⟩
    · intro h; cases h
    · intro _ hSome; cases hSome
    · intro _; exact ⟨rfl, Or.inl rfl⟩
  obtain ⟨⟨hZero, hNotInline, hLic, hUnlic⟩, hPage⟩ := hFold (initialVaultsInteraction p) events hInit rfl
  refine ⟨hZero, hNotInline, ?_, ?_⟩
  · intro hL hSome
    exact hLic ((congrArg (·.licensed) hPage).trans hL) hSome
  · intro hU
    exact hUnlic ((congrArg (·.licensed) hPage).trans hU)

/-! ### Wizard Persistent 3-Layer Frame Invariance (Zero Flicker) -/

inductive WizardEvent where
  | advanceStep
  | prevStep
  | pickJsonFile
  | beginVerifyKey
  | finishVerifyKey (ok : Bool)
  | switchLanguage
  deriving DecidableEq, Repr

structure WizardFrameState where
  stepIndex       : Nat
  verifying       : Bool
  verified        : Bool
  outerFrameId    : Nat
  footerBarId     : Nat
  stageContentGen : Nat
  outerTeardowns  : Nat
  deriving DecidableEq, Repr

def initialWizardFrame : WizardFrameState :=
  { stepIndex       := 1
    verifying       := false
    verified        := false
    outerFrameId    := 0
    footerBarId     := 0
    stageContentGen := 0
    outerTeardowns  := 0 }

/-- Buggy wizard model: every step transition or Step 6/6 verify state change calls root
    `Children.Clear()`, tearing down and recreating the entire outer shell and footer button bar. -/
def stepWizardBuggyFullRebuild (s : WizardFrameState) (ev : WizardEvent) : WizardFrameState :=
  match ev with
  | .advanceStep =>
    { s with
      stepIndex       := min 6 (s.stepIndex + 1)
      outerFrameId    := s.outerFrameId + 1
      footerBarId     := s.footerBarId + 1
      stageContentGen := s.stageContentGen + 1
      outerTeardowns  := s.outerTeardowns + 1 }
  | .prevStep =>
    { s with
      stepIndex       := max 1 (s.stepIndex - 1)
      outerFrameId    := s.outerFrameId + 1
      footerBarId     := s.footerBarId + 1
      stageContentGen := s.stageContentGen + 1
      outerTeardowns  := s.outerTeardowns + 1 }
  | .pickJsonFile =>
    { s with
      outerFrameId    := s.outerFrameId + 1
      footerBarId     := s.footerBarId + 1
      stageContentGen := s.stageContentGen + 1
      outerTeardowns  := s.outerTeardowns + 1 }
  | .beginVerifyKey =>
    { s with
      verifying       := true
      outerFrameId    := s.outerFrameId + 1
      footerBarId     := s.footerBarId + 1
      stageContentGen := s.stageContentGen + 1
      outerTeardowns  := s.outerTeardowns + 1 }
  | .finishVerifyKey ok =>
    { s with
      verifying       := false
      verified        := ok
      outerFrameId    := s.outerFrameId + 1
      footerBarId     := s.footerBarId + 1
      stageContentGen := s.stageContentGen + 1
      outerTeardowns  := s.outerTeardowns + 1 }
  | .switchLanguage =>
    { s with
      outerFrameId    := s.outerFrameId + 1
      footerBarId     := s.footerBarId + 1
      stageContentGen := s.stageContentGen + 1
      outerTeardowns  := s.outerTeardowns + 1 }

/-- Canonical persistent 3-layer wizard shell (`FixedHeader + SwappableStage + FixedFooterBar`):
    only swaps the inner stage or updates footer button labels/enabled states in place;
    NEVER tears down the outer shell or footer bar. -/
def stepWizardPersistentFrame (s : WizardFrameState) (ev : WizardEvent) : WizardFrameState :=
  match ev with
  | .advanceStep        => { s with stepIndex := min 6 (s.stepIndex + 1), stageContentGen := s.stageContentGen + 1 }
  | .prevStep           => { s with stepIndex := max 1 (s.stepIndex - 1), stageContentGen := s.stageContentGen + 1 }
  | .pickJsonFile       => { s with stageContentGen := s.stageContentGen + 1 }
  | .beginVerifyKey     => { s with verifying := true }
  | .finishVerifyKey ok => { s with verifying := false, verified := ok }
  | .switchLanguage     => { s with stageContentGen := s.stageContentGen + 1 }

def runWizardBuggy (s : WizardFrameState) (events : List WizardEvent) : WizardFrameState :=
  events.foldl stepWizardBuggyFullRebuild s

def runWizardPersistent (s : WizardFrameState) (events : List WizardEvent) : WizardFrameState :=
  events.foldl stepWizardPersistentFrame s

/-- Standard 7-event Muse setup walkthrough (Step 1→6 + begin verify + finish verify). -/
def canonicalMuseWizardFlow : List WizardEvent :=
  [ .advanceStep, .advanceStep, .advanceStep, .advanceStep, .advanceStep
  , .beginVerifyKey, .finishVerifyKey true ]

/-- **Constructive Counterexample (Screenshot 4/5 Wizard Footer Flicker)**:
    The buggy full-rebuild wizard tears down and recreates the outer shell & footer bar
    `7` times (`≥ 7`) during a single walkthrough. -/
theorem buggy_full_rebuild_wizard_causes_outer_teardowns :
    let sBuggy := runWizardBuggy initialWizardFrame canonicalMuseWizardFlow
    sBuggy.outerTeardowns = 7 ∧
    sBuggy.outerTeardowns ≥ 7 ∧
    sBuggy.footerBarId ≠ initialWizardFrame.footerBarId := by
  decide

private theorem stepWizardPersistentFrame_preserves_outer (s : WizardFrameState) (ev : WizardEvent) :
    (stepWizardPersistentFrame s ev).outerTeardowns = s.outerTeardowns ∧
    (stepWizardPersistentFrame s ev).outerFrameId = s.outerFrameId ∧
    (stepWizardPersistentFrame s ev).footerBarId = s.footerBarId := by
  cases ev <;> exact ⟨rfl, rfl, rfl⟩

/-- **Wizard Persistent Frame Invariance Theorem (Zero Flicker)**:
    Under the persistent 3-layer shell, ANY arbitrary sequence of wizard events `events`
    incurs `0` outer/footer teardowns and preserves both `outerFrameId` and `footerBarId`
    identically. -/
theorem wizard_persistent_frame_zero_outer_teardowns (events : List WizardEvent) :
    let sFinal := runWizardPersistent initialWizardFrame events
    sFinal.outerTeardowns = 0 ∧
    sFinal.outerFrameId = initialWizardFrame.outerFrameId ∧
    sFinal.footerBarId = initialWizardFrame.footerBarId := by
  suffices hGen : ∀ (s : WizardFrameState),
      (runWizardPersistent s events).outerTeardowns = s.outerTeardowns ∧
      (runWizardPersistent s events).outerFrameId = s.outerFrameId ∧
      (runWizardPersistent s events).footerBarId = s.footerBarId by
    exact hGen initialWizardFrame
  induction events with
  | nil =>
    intro s
    exact ⟨rfl, rfl, rfl⟩
  | cons ev rest ih =>
    intro s
    simp only [runWizardPersistent, List.foldl_cons]
    have hStep := stepWizardPersistentFrame_preserves_outer s ev
    have hRest := ih (stepWizardPersistentFrame s ev)
    exact ⟨hRest.1.trans hStep.1, hRest.2.1.trans hStep.2.1, hRest.2.2.trans hStep.2.2⟩

/-! ## Part 4: Idempotent Unlock State Machine & Explorer Render Termination -/

/-- State of the Demo Drive unlock & Dedicated Explorer UI dispatcher loop. -/
structure ExplorerLoopState where
  connected      : Bool
  epoch          : Nat
  pendingLoads   : Nat
  pendingChanged : Nat
  rendered       : Bool
  deriving DecidableEq, Repr

/-- Initial state right after clicking "PlainDrive で開く" on the Demo Drive (`pendingLoads = 1`). -/
def openExplorerState (connected : Bool) (epoch : Nat) : ExplorerLoopState :=
  { connected      := connected
    epoch          := epoch
    pendingLoads   := 1
    pendingChanged := 0
    rendered       := false }

/-- Non-idempotent `Connect` (buggy): unconditionally bumps `epoch` and fires `Changed` even
    when `connected = true`! -/
def connectBuggy (_wasConnected : Bool) (epoch : Nat) : Bool × Nat × Bool :=
  (true, epoch + 1, true)

/-- Idempotent `Connect` (fixed): if already `connected = true`, leaves `epoch` unchanged and
    does NOT fire `Changed`. -/
def connectFixed (wasConnected : Bool) (epoch : Nat) : Bool × Nat × Bool :=
  if wasConnected then
    (true, epoch, false)
  else
    (true, epoch + 1, true)

theorem idempotent_connect_noop_when_connected (epoch : Nat) :
    connectFixed true epoch = (true, epoch, false) ∧
    connectBuggy true epoch = (true, epoch + 1, true) := by
  exact ⟨rfl, rfl⟩

/-- One UI dispatcher tick under buggy non-idempotent `Connect`:
    `Load` calls `connectBuggy`, which fires `Changed` synchronously, and `OnUnlockChanged`
    re-enqueues `Load` before the render pass can run (`rendered := false`). -/
def stepExplorerBuggy (s : ExplorerLoopState) : ExplorerLoopState :=
  match s.pendingLoads with
  | 0 => s
  | n + 1 =>
    let (conn', epoch', fired) := connectBuggy s.connected s.epoch
    if fired then
      -- Synchronous `Changed` -> `OnUnlockChanged` re-enqueues `Load`, preempting paint!
      { connected      := conn'
        epoch          := epoch'
        pendingLoads   := n + 1
        pendingChanged := 0
        rendered       := false }
    else
      { connected      := conn'
        epoch          := epoch'
        pendingLoads   := n
        pendingChanged := 0
        rendered       := (n == 0) }

/-- One UI dispatcher tick under fixed idempotent `Connect`:
    when already connected, `connectFixed` does NOT fire `Changed`, so `pendingLoads` drains to `0`
    and the Explorer completes painting (`rendered = true`). -/
def stepExplorerFixed (s : ExplorerLoopState) : ExplorerLoopState :=
  match s.pendingLoads with
  | 0 => s
  | n + 1 =>
    let (conn', epoch', fired) := connectFixed s.connected s.epoch
    if fired then
      { connected      := conn'
        epoch          := epoch'
        pendingLoads   := n + 1
        pendingChanged := 0
        rendered       := false }
    else
      { connected      := conn'
        epoch          := epoch'
        pendingLoads   := n
        pendingChanged := 0
        rendered       := (n == 0) }

def iterateStep {α : Type} (f : α → α) : Nat → α → α
  | 0,     x => x
  | k + 1, x => iterateStep f k (f x)

/-- **Constructive Counterexample (Screenshot 2 Black-Screen Freeze)**:
    With non-idempotent `connectBuggy`, opening Explorer from ANY initial connection state
    traps the UI dispatcher in an infinite loop: for EVERY step count `k : Nat`,
    `rendered = false`, `pendingLoads = 1`, and `epoch = epoch₀ + k` (never renders!). -/
theorem buggy_non_idempotent_connect_loops_forever_before_render
    (connected : Bool) (epoch k : Nat) :
    let s := iterateStep stepExplorerBuggy k (openExplorerState connected epoch)
    s.rendered = false ∧ s.pendingLoads = 1 ∧ s.epoch = epoch + k := by
  induction k generalizing connected epoch with
  | zero =>
    simp [iterateStep, openExplorerState]
  | succ k ih =>
    simp only [iterateStep]
    have hOne : stepExplorerBuggy (openExplorerState connected epoch) =
        openExplorerState true (epoch + 1) := by
      rfl
    rw [hOne]
    have hNext := ih true (epoch + 1)
    refine ⟨hNext.1, hNext.2.1, ?_⟩
    omega

/-- Well-founded termination measure for the idempotent Explorer event loop. -/
def explorerMeasure (s : ExplorerLoopState) : Nat :=
  (if s.connected then 0 else 1) + s.pendingLoads

/-- **Well-Founded Measure Strict Decrease Theorem**:
    Every active tick (`pendingLoads > 0`) strictly decreases `explorerMeasure` by `1`. -/
theorem explorer_fixed_measure_strictly_decreases (s : ExplorerLoopState) (hActive : s.pendingLoads > 0) :
    explorerMeasure (stepExplorerFixed s) + 1 = explorerMeasure s ∧
    explorerMeasure (stepExplorerFixed s) < explorerMeasure s := by
  cases hP : s.pendingLoads with
  | zero => omega
  | succ n =>
    cases hC : s.connected <;> simp [stepExplorerFixed, connectFixed, explorerMeasure, hP, hC] <;> omega

/-- **General Well-Founded Termination Theorem**:
    From ANY state `s` with arbitrary queued loads `s.pendingLoads ≥ 1`, iterating
    `stepExplorerFixed` for `m = explorerMeasure s` steps reaches a quiescent rendered state
    (`rendered = true ∧ pendingLoads = 0 ∧ pendingChanged = 0`). -/
theorem idempotent_connect_terminates_from_any_pending (s : ExplorerLoopState) (hPos : s.pendingLoads > 0) :
    let sFinal := iterateStep stepExplorerFixed (explorerMeasure s) s
    sFinal.rendered = true ∧ sFinal.pendingLoads = 0 ∧ sFinal.pendingChanged = 0 := by
  suffices hRec : ∀ (m : Nat) (st : ExplorerLoopState),
      explorerMeasure st = m → st.pendingLoads > 0 →
      let sFinal := iterateStep stepExplorerFixed m st
      sFinal.rendered = true ∧ sFinal.pendingLoads = 0 ∧ sFinal.pendingChanged = 0 by
    exact hRec (explorerMeasure s) s rfl hPos
  intro m
  induction m with
  | zero =>
    intro st hM hP
    unfold explorerMeasure at hM
    omega
  | succ m ih =>
    intro st hM hP
    cases hPending : st.pendingLoads with
    | zero => omega
    | succ n =>
      cases hConn : st.connected with
      | false =>
        simp only [iterateStep]
        have hStep : stepExplorerFixed st =
            { connected := true, epoch := st.epoch + 1, pendingLoads := n + 1, pendingChanged := 0, rendered := false } := by
          simp [stepExplorerFixed, connectFixed, hPending, hConn]
        rw [hStep]
        apply ih
        · unfold explorerMeasure at hM ⊢
          simp [hPending, hConn] at hM ⊢
          omega
        · simp
      | true =>
        simp only [iterateStep]
        have hStep : stepExplorerFixed st =
            { connected := true, epoch := st.epoch, pendingLoads := n, pendingChanged := 0, rendered := (n == 0) } := by
          simp [stepExplorerFixed, connectFixed, hPending, hConn]
        rw [hStep]
        cases n with
        | zero =>
          unfold explorerMeasure at hM
          simp [hPending, hConn] at hM
          subst hM
          simp [iterateStep]
        | succ n' =>
          apply ih
          · unfold explorerMeasure at hM ⊢
            simp [hPending, hConn] at hM ⊢
            omega
          · simp

private theorem stepExplorerFixed_quiescent_noop (s : ExplorerLoopState) (hZero : s.pendingLoads = 0) :
    stepExplorerFixed s = s := by
  unfold stepExplorerFixed
  rw [hZero]

private theorem iterateStep_fixedpoint {α : Type} (f : α → α) (x : α) (hFix : f x = x) (k : Nat) :
    iterateStep f k x = x := by
  induction k with
  | zero => rfl
  | succ k ih => simp [iterateStep, hFix, ih]

/-- **2-Step Bounded Termination & Quiescent Render Reachability Theorem**:
    From ANY initial `(connected, epoch)`, after `openExplorerState`:
    1. There exists `k ≤ 2` (specifically `k = 1` if already connected, `k = 2` if disconnected)
       such that after `k` ticks, `rendered = true ∧ pendingLoads = 0 ∧ pendingChanged = 0`.
    2. For ALL `m ≥ 2`, the loop stays permanently at that exact rendered quiescent state
       (with `epoch` bumped at most once when transitioning `false → true`, and `0` times when
       already connected!). -/
theorem idempotent_connect_terminates_and_renders (connected : Bool) (epoch : Nat) :
    (∃ k, k ≤ 2 ∧
      let sK := iterateStep stepExplorerFixed k (openExplorerState connected epoch)
      sK.rendered = true ∧ sK.pendingLoads = 0 ∧ sK.pendingChanged = 0) ∧
    (∀ m, 2 ≤ m →
      let sM := iterateStep stepExplorerFixed m (openExplorerState connected epoch)
      sM.rendered = true ∧
      sM.pendingLoads = 0 ∧
      sM.pendingChanged = 0 ∧
      sM.epoch = (if connected then epoch else epoch + 1)) := by
  cases connected with
  | true =>
    constructor
    · refine ⟨1, by omega, ?_⟩
      simp [iterateStep, stepExplorerFixed, connectFixed, openExplorerState]
    · intro m hm
      obtain ⟨r, rfl⟩ : ∃ r, m = r + 1 := ⟨m - 1, by omega⟩
      have h1 : stepExplorerFixed (openExplorerState true epoch) =
          { connected := true, epoch := epoch, pendingLoads := 0, pendingChanged := 0, rendered := true } := by
        rfl
      have hIter : iterateStep stepExplorerFixed (r + 1) (openExplorerState true epoch) =
          { connected := true, epoch := epoch, pendingLoads := 0, pendingChanged := 0, rendered := true } := by
        simp only [iterateStep, h1]
        exact iterateStep_fixedpoint stepExplorerFixed _ rfl r
      simp [hIter]
  | false =>
    constructor
    · refine ⟨2, by omega, ?_⟩
      simp [iterateStep, stepExplorerFixed, connectFixed, openExplorerState]
    · intro m hm
      obtain ⟨r, rfl⟩ : ∃ r, m = r + 2 := ⟨m - 2, by omega⟩
      have h1 : stepExplorerFixed (openExplorerState false epoch) =
          { connected := true, epoch := epoch + 1, pendingLoads := 1, pendingChanged := 0, rendered := false } := by
        rfl
      have h2 : stepExplorerFixed
          { connected := true, epoch := epoch + 1, pendingLoads := 1, pendingChanged := 0, rendered := false } =
          { connected := true, epoch := epoch + 1, pendingLoads := 0, pendingChanged := 0, rendered := true } := by
        rfl
      have hIter : iterateStep stepExplorerFixed (r + 2) (openExplorerState false epoch) =
          { connected := true, epoch := epoch + 1, pendingLoads := 0, pendingChanged := 0, rendered := true } := by
        have hStep1 : iterateStep stepExplorerFixed (r + 2) (openExplorerState false epoch) =
            iterateStep stepExplorerFixed (r + 1) (stepExplorerFixed (openExplorerState false epoch)) := rfl
        rw [hStep1, h1]
        have hStep2 : iterateStep stepExplorerFixed (r + 1)
            { connected := true, epoch := epoch + 1, pendingLoads := 1, pendingChanged := 0, rendered := false } =
            iterateStep stepExplorerFixed r
              (stepExplorerFixed { connected := true, epoch := epoch + 1, pendingLoads := 1, pendingChanged := 0, rendered := false }) := rfl
        rw [hStep2, h2]
        exact iterateStep_fixedpoint stepExplorerFixed _ rfl r
      simp [hIter]

/-! ## Part 5: Dedicated Explorer Range Selection, Tab Isolation & Shortcut Focus Boundary -/

/-! ### 5.1 `BandSelectionStage` 3-State Minimality -/

/-- Exact 3-state rubber-band selection lifecycle bound 1:1 to C# `BandSelectionStage` via `bindings.json`. -/
inductive BandSelectionStage where
  | idle
  | clickPending
  | dragging
  deriving DecidableEq, Repr

/-- Observable view of `BandSelectionStage`: `(pointerCaptured, bandVisible)`. -/
def observeBandStage : BandSelectionStage → Bool × Bool
  | .idle         => (false, false)
  | .clickPending => (true,  false)
  | .dragging     => (true,  true)

/-- Drag activation threshold in DIPs (`|dx| ≥ 2 ∨ |dy| ≥ 2`). -/
def dragThresholdDip : Int := 2

def exceedsDragThreshold (dx dy : Int) : Bool :=
  decide (dragThresholdDip ≤ (dx.natAbs : Int) ∨ dragThresholdDip ≤ (dy.natAbs : Int))

inductive BandSelectionOp where
  | pointerDown
  | pointerMove (dx dy : Int)
  | pointerUp
  | cancel
  deriving DecidableEq, Repr

def stepBandStage (stage : BandSelectionStage) (op : BandSelectionOp) : BandSelectionStage :=
  match stage, op with
  | .idle,         .pointerDown      => .clickPending
  | .idle,         _                 => .idle
  | .clickPending, .pointerMove dx dy => if exceedsDragThreshold dx dy then .dragging else .clickPending
  | .clickPending, .pointerUp        => .idle
  | .clickPending, .cancel           => .idle
  | .clickPending, .pointerDown      => .clickPending
  | .dragging,     .pointerUp        => .idle
  | .dragging,     .cancel           => .idle
  | .dragging,     _                 => .dragging

/-- **3-State Minimality Lower Bound for `BandSelectionStage`**:
    No representation with fewer than 3 states (`n < 3`) can faithfully distinguish
    `idle`, `clickPending`, and `dragging`. -/
theorem bandSelectionStage_lower_bound_ge_3 (n : Nat) (hn : n < 3) :
    ¬ ∃ (enc : BandSelectionStage → Fin n) (obs : Fin n → Bool × Bool),
        ∀ s, obs (enc s) = observeBandStage s := by
  intro ⟨enc, obs, hOk⟩
  have h12 : (enc .idle).val ≠ (enc .clickPending).val := by
    intro h
    have hEq := congrArg obs (Fin.ext h)
    rw [hOk .idle, hOk .clickPending] at hEq
    exact absurd hEq (by decide)
  have h13 : (enc .idle).val ≠ (enc .dragging).val := by
    intro h
    have hEq := congrArg obs (Fin.ext h)
    rw [hOk .idle, hOk .dragging] at hEq
    exact absurd hEq (by decide)
  have h23 : (enc .clickPending).val ≠ (enc .dragging).val := by
    intro h
    have hEq := congrArg obs (Fin.ext h)
    rw [hOk .clickPending, hOk .dragging] at hEq
    exact absurd hEq (by decide)
  have b1 := (enc .idle).isLt
  have b2 := (enc .clickPending).isLt
  have b3 := (enc .dragging).isLt
  omega

/-! ### 5.2 Rubber-Band Rectangle Algebra, Viewport Clamping, Mid-Drag Shrink & Empty-Click Release -/

structure UiRect where
  left   : Int
  top    : Int
  right  : Int
  bottom : Int
  deriving DecidableEq, Repr

def UiRect.WellFormed (r : UiRect) : Prop :=
  r.left ≤ r.right ∧ r.top ≤ r.bottom

def UiRect.Within (inner outer : UiRect) : Prop :=
  outer.left ≤ inner.left ∧ inner.right ≤ outer.right ∧
  outer.top ≤ inner.top ∧ inner.bottom ≤ outer.bottom

structure UiPoint where
  x : Int
  y : Int
  deriving DecidableEq, Repr

def clampInt (lo hi v : Int) : Int :=
  max lo (min hi v)

def clampPoint (vp : UiRect) (p : UiPoint) : UiPoint :=
  { x := clampInt vp.left vp.right p.x
    y := clampInt vp.top vp.bottom p.y }

def rectFromPoints (a b : UiPoint) : UiRect :=
  { left   := min a.x b.x
    top    := min a.y b.y
    right  := max a.x b.x
    bottom := max a.y b.y }

/-- Clamps both anchor and pointer coordinates into the items viewport before forming the marquee
    rectangle so the visual selection box can NEVER bleed into the column header or folder tree. -/
def clampBandToViewport (vp : UiRect) (anchor current : UiPoint) : UiRect :=
  rectFromPoints (clampPoint vp anchor) (clampPoint vp current)

theorem band_clamped_within_viewport (vp : UiRect) (hVp : vp.WellFormed)
    (anchor current : UiPoint) :
    let band := clampBandToViewport vp anchor current
    band.WellFormed ∧ band.Within vp := by
  unfold UiRect.WellFormed at hVp
  simp only [clampBandToViewport, rectFromPoints, clampPoint, clampInt, UiRect.WellFormed, UiRect.Within]
  omega

/-- Closed 2D AABB intersection matching WPF/WinUI `Rect.IntersectsWith`. -/
def rectIntersects (a b : UiRect) : Bool :=
  decide (a.left ≤ b.right ∧ b.left ≤ a.right ∧ a.top ≤ b.bottom ∧ b.top ≤ a.bottom)

structure ExplorerItemSpec where
  id      : Nat
  bounds  : UiRect
  isGhost : Bool
  deriving DecidableEq, Repr

/-- A row hits the marquee iff it is non-ghost, visible within `vp`, and intersects `band`. -/
def rowHitsBand (vp band : UiRect) (row : ExplorerItemSpec) : Bool :=
  !row.isGhost && rectIntersects vp row.bounds && rectIntersects band row.bounds

/-- Canonical marquee selection evaluation (`additive := ctrl || itemCheckBoxes`).
    Recomputed purely from `(initialSelection, currentBand)` on every pointer move so shrinking
    the band mid-drag immediately unselects non-initial rows that exit the rectangle. -/
def selectInBand (rows : List ExplorerItemSpec) (vp band : UiRect)
    (ctrl itemCheckBoxes : Bool) (initialSelection : List Nat) : List Nat :=
  let additive := ctrl || itemCheckBoxes
  (rows.filter fun row =>
    !row.isGhost && (rowHitsBand vp band row || (additive && initialSelection.contains row.id))).map (·.id)

/-- Selection outcome when releasing the pointer at `stage`:
    - In `.clickPending` (`< 2 DIP` move): clears all selection when `ctrl = false` regardless of
      `itemCheckBoxes`, and preserves non-ghost `initialSelection` when `ctrl = true`.
    - In `.dragging`: commits `selectInBand`. -/
def releaseBandSelection (stage : BandSelectionStage) (rows : List ExplorerItemSpec)
    (vp band : UiRect) (ctrl itemCheckBoxes : Bool) (initialSelection : List Nat) : List Nat :=
  match stage with
  | .idle =>
    (rows.filter fun r => !r.isGhost && initialSelection.contains r.id).map (·.id)
  | .clickPending =>
    if ctrl then
      (rows.filter fun r => !r.isGhost && initialSelection.contains r.id).map (·.id)
    else
      []
  | .dragging =>
    selectInBand rows vp band ctrl itemCheckBoxes initialSelection

/-- **Replace vs Additive Marquee Exactness Theorem**:
    - When `¬(ctrl || itemCheckBoxes)`: selects strictly the non-ghost, viewport-visible rows
      intersecting `band`.
    - When `ctrl || itemCheckBoxes`: selects strictly the non-ghost rows that either intersect
      `band` (while visible in `vp`) or belong to `initialSelection`. -/
theorem marquee_replace_vs_additive_exact (rows : List ExplorerItemSpec) (vp band : UiRect)
    (ctrl itemCheckBoxes : Bool) (initialSelection : List Nat) (id : Nat) :
    ((ctrl || itemCheckBoxes) = false →
      (id ∈ selectInBand rows vp band ctrl itemCheckBoxes initialSelection ↔
        ∃ r ∈ rows, r.id = id ∧ r.isGhost = false ∧
          rectIntersects vp r.bounds = true ∧ rectIntersects band r.bounds = true)) ∧
    ((ctrl || itemCheckBoxes) = true →
      (id ∈ selectInBand rows vp band ctrl itemCheckBoxes initialSelection ↔
        ∃ r ∈ rows, r.id = id ∧ r.isGhost = false ∧
          ((rectIntersects vp r.bounds = true ∧ rectIntersects band r.bounds = true) ∨
            initialSelection.contains r.id = true))) := by
  constructor
  · intro hNotAdd
    simp only [selectInBand, hNotAdd, Bool.false_and, Bool.or_false, rowHitsBand,
      List.mem_map, List.mem_filter]
    constructor
    · rintro ⟨r, ⟨hMem, hCond⟩, hId⟩
      simp only [Bool.and_eq_true, Bool.not_eq_true'] at hCond
      exact ⟨r, hMem, hId, hCond.1, hCond.2.1.2, hCond.2.2⟩
    · rintro ⟨r, hMem, hId, hNotGhost, hVis, hHit⟩
      exact ⟨r, ⟨hMem, by simp [hNotGhost, hVis, hHit]⟩, hId⟩
  · intro hAdd
    simp only [selectInBand, hAdd, Bool.true_and, rowHitsBand,
      List.mem_map, List.mem_filter]
    constructor
    · rintro ⟨r, ⟨hMem, hCond⟩, hId⟩
      simp only [Bool.and_eq_true, Bool.or_eq_true, Bool.not_eq_true'] at hCond
      rcases hCond with ⟨hNotGhost, hOr⟩
      cases hOr with
      | inl hHit => exact ⟨r, hMem, hId, hNotGhost, Or.inl ⟨hHit.1.2, hHit.2⟩⟩
      | inr hInit => exact ⟨r, hMem, hId, hNotGhost, Or.inr hInit⟩
    · rintro ⟨r, hMem, hId, hNotGhost, hOr⟩
      refine ⟨r, ⟨hMem, ?_⟩, hId⟩
      cases hOr with
      | inl hHit => simp [hNotGhost, hHit.1, hHit.2]
      | inr hInit =>
        rw [List.contains_iff_mem] at hInit
        simp [hNotGhost, hInit]

/-- **Mid-Drag Shrink Unselection Theorem**:
    If a non-initial row `r` (with unique ID in `rows`) enters `expanded` during a marquee drag
    and then leaves `shrunk` before release, `r` is immediately unselected in `shrunk` (even in
    additive mode!), while every non-ghost initial selection row `r0` remains preserved in additive mode. -/
theorem marquee_mid_drag_shrink_unselects_non_initial
    (rows : List ExplorerItemSpec) (vp expanded shrunk : UiRect)
    (ctrl itemCheckBoxes : Bool) (initialSelection : List Nat)
    (r : ExplorerItemSpec)
    (hMem : r ∈ rows)
    (hUnique : ∀ r' ∈ rows, r'.id = r.id → r' = r)
    (hNotGhost : r.isGhost = false)
    (hHitExp : rowHitsBand vp expanded r = true)
    (hMissShrunk : rowHitsBand vp shrunk r = false)
    (hNotInit : initialSelection.contains r.id = false) :
    r.id ∈ selectInBand rows vp expanded ctrl itemCheckBoxes initialSelection ∧
    r.id ∉ selectInBand rows vp shrunk ctrl itemCheckBoxes initialSelection ∧
    ((ctrl || itemCheckBoxes) = true →
      ∀ r0 ∈ rows, r0.isGhost = false → initialSelection.contains r0.id = true →
        r0.id ∈ selectInBand rows vp shrunk ctrl itemCheckBoxes initialSelection) := by
  refine ⟨?_, ?_, ?_⟩
  · simp only [selectInBand, List.mem_map, List.mem_filter]
    exact ⟨r, ⟨hMem, by simp [hNotGhost, hHitExp]⟩, rfl⟩
  · simp only [selectInBand, List.mem_map, List.mem_filter]
    rintro ⟨r', ⟨hMem', hCond⟩, hId⟩
    have hEq := hUnique r' hMem' hId
    subst hEq
    simp only [hNotGhost, Bool.not_false, hMissShrunk, Bool.false_or,
      hNotInit, Bool.and_false] at hCond
    cases hCond
  · intro hAdd r0 hMem0 hNG0 hInit0
    simp only [selectInBand, List.mem_map, List.mem_filter]
    exact ⟨r0, ⟨hMem0, by simp only [hAdd, hNG0, Bool.not_false, Bool.true_and, hInit0, Bool.or_true]⟩, rfl⟩

/-- **Empty-Click Clear vs Ctrl-Preserve Theorem**:
    A pointer down + move strictly below `2` DIP (`|dx| < 2 ∧ |dy| < 2`) remains in `.clickPending`;
    on release, `ctrl = false` clears selection to `[]` regardless of `itemCheckBoxes`, while
    `ctrl = true` preserves all non-ghost `initialSelection` rows regardless of `itemCheckBoxes`. -/
theorem empty_click_clears_unless_ctrl
    (rows : List ExplorerItemSpec) (vp band : UiRect)
    (dx dy : Int) (hSmallX : dx.natAbs < 2) (hSmallY : dy.natAbs < 2)
    (itemCheckBoxes : Bool) (initialSelection : List Nat) :
    let stage := stepBandStage (stepBandStage .idle .pointerDown) (.pointerMove dx dy)
    stage = .clickPending ∧
    releaseBandSelection stage rows vp band false itemCheckBoxes initialSelection = [] ∧
    releaseBandSelection stage rows vp band true itemCheckBoxes initialSelection =
      (rows.filter fun r => !r.isGhost && initialSelection.contains r.id).map (·.id) := by
  have hNotExceed : exceedsDragThreshold dx dy = false := by
    unfold exceedsDragThreshold dragThresholdDip
    simp only [decide_eq_false_iff_not]
    omega
  have hStage : stepBandStage (stepBandStage .idle .pointerDown) (.pointerMove dx dy) = .clickPending := by
    simp [stepBandStage, hNotExceed]
  refine ⟨hStage, ?_, ?_⟩
  · simp [hStage, releaseBandSelection]
  · simp [hStage, releaseBandSelection]

/-! ### 5.3 Shift+Click Contiguous Range & Universal Ghost-Row Exclusion -/

private def selectShiftRangeAux (lo hi : Nat) (ctrl : Bool) (prior : List Nat) :
    Nat → List ExplorerItemSpec → List Nat
  | _, [] => []
  | idx, r :: rs =>
    let inRange := decide (lo ≤ idx ∧ idx ≤ hi)
    let keepPrior := ctrl && prior.contains r.id
    if !r.isGhost && (inRange || keepPrior) then
      r.id :: selectShiftRangeAux lo hi ctrl prior (idx + 1) rs
    else
      selectShiftRangeAux lo hi ctrl prior (idx + 1) rs

/-- Canonical `Shift+Click` (and `Ctrl+Shift+Click`) range selection across `[min anchor target, max anchor target]`. -/
def selectShiftRange (rows : List ExplorerItemSpec) (anchor target : Nat)
    (ctrl : Bool) (prior : List Nat) : List Nat :=
  selectShiftRangeAux (min anchor target) (max anchor target) ctrl prior 0 rows

def toggleItemSelection (rows : List ExplorerItemSpec) (targetId : Nat) (prior : List Nat) : List Nat :=
  (rows.filter fun r =>
    !r.isGhost && (if r.id == targetId then !prior.contains r.id else prior.contains r.id)).map (·.id)

def selectAllItems (rows : List ExplorerItemSpec) : List Nat :=
  (rows.filter fun r => !r.isGhost).map (·.id)

def setItemCheckbox (rows : List ExplorerItemSpec) (targetId : Nat) (checked : Bool) (prior : List Nat) : List Nat :=
  (rows.filter fun r =>
    !r.isGhost && (if r.id == targetId then checked else prior.contains r.id)).map (·.id)

/-- Unified algebra of all Dedicated Explorer selection operations. -/
inductive ExplorerSelectionOp where
  | marquee (vp band : UiRect) (ctrl itemCheckBoxes : Bool) (initialSelection : List Nat)
  | bandRelease (stage : BandSelectionStage) (vp band : UiRect) (ctrl itemCheckBoxes : Bool) (initialSelection : List Nat)
  | shiftRange (anchor target : Nat) (ctrl : Bool) (prior : List Nat)
  | ctrlToggle (targetId : Nat) (prior : List Nat)
  | selectAll
  | checkboxToggle (targetId : Nat) (checked : Bool) (prior : List Nat)
  deriving DecidableEq, Repr

def applyExplorerSelectionOp (rows : List ExplorerItemSpec) (op : ExplorerSelectionOp) : List Nat :=
  match op with
  | .marquee vp band ctrl cb init           => selectInBand rows vp band ctrl cb init
  | .bandRelease st vp band ctrl cb init    => releaseBandSelection st rows vp band ctrl cb init
  | .shiftRange anchor target ctrl prior    => selectShiftRange rows anchor target ctrl prior
  | .ctrlToggle targetId prior              => toggleItemSelection rows targetId prior
  | .selectAll                              => selectAllItems rows
  | .checkboxToggle targetId checked prior  => setItemCheckbox rows targetId checked prior

private theorem selectShiftRangeAux_mem_iff (lo hi : Nat) (ctrl : Bool) (prior : List Nat)
    (base : Nat) (rows : List ExplorerItemSpec) (id : Nat) :
    id ∈ selectShiftRangeAux lo hi ctrl prior base rows ↔
      ∃ (offset : Nat) (hOff : offset < rows.length),
        let r := rows[offset]
        r.id = id ∧ r.isGhost = false ∧
        ((lo ≤ base + offset ∧ base + offset ≤ hi) ∨ (ctrl = true ∧ prior.contains r.id = true)) := by
  induction rows generalizing base with
  | nil =>
    simp [selectShiftRangeAux]
  | cons r rs ih =>
    unfold selectShiftRangeAux
    by_cases hCond : (!r.isGhost && (decide (lo ≤ base ∧ base ≤ hi) || (ctrl && prior.contains r.id))) = true
    · simp only [hCond, ↓reduceIte, List.mem_cons]
      rw [ih (base + 1)]
      simp only [Bool.and_eq_true, Bool.or_eq_true, Bool.not_eq_true', decide_eq_true_eq] at hCond
      constructor
      · intro h
        cases h with
        | inl hEq =>
          refine ⟨0, by simp, hEq.symm, hCond.1, ?_⟩
          simpa using hCond.2
        | inr hTail =>
          obtain ⟨off, hOff, hId, hNG, hOr⟩ := hTail
          refine ⟨off + 1, by simp; omega, hId, hNG, ?_⟩
          have hAdd : base + (off + 1) = base + 1 + off := by omega
          simpa [hAdd] using hOr
      · rintro ⟨off, hOff, hId, hNG, hOr⟩
        cases off with
        | zero =>
          exact Or.inl hId.symm
        | succ off' =>
          right
          refine ⟨off', by simp at hOff; omega, hId, hNG, ?_⟩
          have hAdd : base + 1 + off' = base + (off' + 1) := by omega
          simpa [hAdd] using hOr
    · simp only [hCond, Bool.false_eq_true, ↓reduceIte]
      rw [ih (base + 1)]
      constructor
      · rintro ⟨off, hOff, hId, hNG, hOr⟩
        refine ⟨off + 1, by simp; omega, hId, hNG, ?_⟩
        have hAdd : base + (off + 1) = base + 1 + off := by omega
        simpa [hAdd] using hOr
      · rintro ⟨off, hOff, hId, hNG, hOr⟩
        cases off with
        | zero =>
          exfalso
          apply hCond
          simp only [List.getElem_cons_zero] at hNG hOr
          simp only [Nat.add_zero] at hOr
          cases hOr with
          | inl hRng =>
            simp only [hNG, Bool.not_false, Bool.true_and, decide_eq_true hRng, Bool.true_or]
          | inr hPrior =>
            simp only [hNG, Bool.not_false, Bool.true_and, hPrior.1, hPrior.2, Bool.or_true]
        | succ off' =>
          refine ⟨off', by simp at hOff; omega, hId, hNG, ?_⟩
          have hAdd : base + 1 + off' = base + (off' + 1) := by omega
          simpa [hAdd] using hOr

/-- **Shift+Click Contiguous Range Exactness Theorem**:
    Every non-ghost row at index `i ∈ [min anchor target, max anchor target]` is selected, and
    when `ctrl = false`, `selectShiftRange` contains strictly and only those non-ghost rows. -/
theorem shift_range_contiguous_exact (rows : List ExplorerItemSpec) (anchor target : Nat)
    (ctrl : Bool) (prior : List Nat) :
    (∀ (i : Nat) (hi : i < rows.length),
      min anchor target ≤ i → i ≤ max anchor target → rows[i].isGhost = false →
        rows[i].id ∈ selectShiftRange rows anchor target ctrl prior) ∧
    (∀ (id : Nat),
      id ∈ selectShiftRange rows anchor target false prior ↔
        ∃ (i : Nat) (hi : i < rows.length),
          min anchor target ≤ i ∧ i ≤ max anchor target ∧
          rows[i].id = id ∧ rows[i].isGhost = false) := by
  constructor
  · intro i hi hLo hHi hNG
    unfold selectShiftRange
    rw [selectShiftRangeAux_mem_iff]
    exact ⟨i, hi, rfl, hNG, Or.inl ⟨by omega, by omega⟩⟩
  · intro id
    unfold selectShiftRange
    rw [selectShiftRangeAux_mem_iff]
    constructor
    · rintro ⟨i, hi, hId, hNG, hOr⟩
      cases hOr with
      | inl hRng => exact ⟨i, hi, by omega, by omega, hId, hNG⟩
      | inr hAbs => cases hAbs.1
    · rintro ⟨i, hi, hLo, hHi, hId, hNG⟩
      exact ⟨i, hi, hId, hNG, Or.inl ⟨by omega, by omega⟩⟩

/-- **Universal Ghost-Row Exclusion Invariant**:
    Across EVERY Dedicated Explorer selection operation (marquee drag, release, Shift+Click range,
    Ctrl toggle, SelectAll, and checkbox toggle), any selected ID must belong to a non-ghost row;
    consequently no uploading ghost row (`isGhost = true`) can ever enter the selection set. -/
theorem ghost_rows_never_selected (rows : List ExplorerItemSpec) (op : ExplorerSelectionOp) :
    (∀ id ∈ applyExplorerSelectionOp rows op, ∃ r ∈ rows, r.id = id ∧ r.isGhost = false) ∧
    (∀ g ∈ rows, g.isGhost = true → (∀ r ∈ rows, r.id = g.id → r.isGhost = true) →
      g.id ∉ applyExplorerSelectionOp rows op) := by
  have hOnlyNonGhost : ∀ id ∈ applyExplorerSelectionOp rows op, ∃ r ∈ rows, r.id = id ∧ r.isGhost = false := by
    intro id hMem
    cases op with
    | marquee vp band ctrl cb init =>
      simp only [applyExplorerSelectionOp, selectInBand, List.mem_map, List.mem_filter] at hMem
      obtain ⟨r, ⟨hrMem, hrCond⟩, hId⟩ := hMem
      simp only [Bool.and_eq_true, Bool.not_eq_true'] at hrCond
      exact ⟨r, hrMem, hId, hrCond.1⟩
    | bandRelease st vp band ctrl cb init =>
      cases st with
      | idle =>
        simp only [applyExplorerSelectionOp, releaseBandSelection, List.mem_map, List.mem_filter] at hMem
        obtain ⟨r, ⟨hrMem, hrCond⟩, hId⟩ := hMem
        simp only [Bool.and_eq_true, Bool.not_eq_true'] at hrCond
        exact ⟨r, hrMem, hId, hrCond.1⟩
      | clickPending =>
        cases ctrl with
        | false =>
          simp [applyExplorerSelectionOp, releaseBandSelection] at hMem
        | true =>
          simp only [applyExplorerSelectionOp, releaseBandSelection, ↓reduceIte, List.mem_map, List.mem_filter] at hMem
          obtain ⟨r, ⟨hrMem, hrCond⟩, hId⟩ := hMem
          simp only [Bool.and_eq_true, Bool.not_eq_true'] at hrCond
          exact ⟨r, hrMem, hId, hrCond.1⟩
      | dragging =>
        simp only [applyExplorerSelectionOp, releaseBandSelection, selectInBand, List.mem_map, List.mem_filter] at hMem
        obtain ⟨r, ⟨hrMem, hrCond⟩, hId⟩ := hMem
        simp only [Bool.and_eq_true, Bool.not_eq_true'] at hrCond
        exact ⟨r, hrMem, hId, hrCond.1⟩
    | shiftRange anchor target ctrl prior =>
      simp only [applyExplorerSelectionOp, selectShiftRange] at hMem
      rw [selectShiftRangeAux_mem_iff] at hMem
      obtain ⟨i, hi, hId, hNG, _⟩ := hMem
      exact ⟨rows[i], List.getElem_mem hi, hId, hNG⟩
    | ctrlToggle targetId prior =>
      simp only [applyExplorerSelectionOp, toggleItemSelection, List.mem_map, List.mem_filter] at hMem
      obtain ⟨r, ⟨hrMem, hrCond⟩, hId⟩ := hMem
      simp only [Bool.and_eq_true, Bool.not_eq_true'] at hrCond
      exact ⟨r, hrMem, hId, hrCond.1⟩
    | selectAll =>
      simp only [applyExplorerSelectionOp, selectAllItems, List.mem_map, List.mem_filter] at hMem
      obtain ⟨r, ⟨hrMem, hrCond⟩, hId⟩ := hMem
      simp only [Bool.not_eq_true'] at hrCond
      exact ⟨r, hrMem, hId, hrCond⟩
    | checkboxToggle targetId checked prior =>
      simp only [applyExplorerSelectionOp, setItemCheckbox, List.mem_map, List.mem_filter] at hMem
      obtain ⟨r, ⟨hrMem, hrCond⟩, hId⟩ := hMem
      simp only [Bool.and_eq_true, Bool.not_eq_true'] at hrCond
      exact ⟨r, hrMem, hId, hrCond.1⟩
  refine ⟨hOnlyNonGhost, ?_⟩
  intro g _ _ hAllGhost hIn
  obtain ⟨r, hrMem, hId, hNG⟩ := hOnlyNonGhost g.id hIn
  have hG := hAllGhost r hrMem hId
  rw [hG] at hNG
  cases hNG

/-! ### 5.4 Cross-Tab & Cross-Account Selection Isolation (Astra A01) -/

structure ExplorerLocation where
  accountId  : Nat
  folderPath : String
  deriving DecidableEq, Repr

structure ExplorerTabPane where
  tabId         : Nat
  location      : ExplorerLocation
  selectedPaths : List String
  deriving DecidableEq, Repr

/-- Buggy model (Astra A01): keeps a single window-global `globalSelectedPaths` list and
    re-applies it when rebuilding another tab's item list (leaking selection across accounts!). -/
structure BuggyTabbedExplorerState where
  activeTabId         : Nat
  panes               : List ExplorerTabPane
  globalSelectedPaths : List String
  deriving DecidableEq, Repr

def buggyCrossTabRebuild (st : BuggyTabbedExplorerState) (targetTabId : Nat)
    (targetVisibleFiles : List String) : BuggyTabbedExplorerState :=
  let leaked := targetVisibleFiles.filter (fun f => st.globalSelectedPaths.contains f)
  { st with
    activeTabId := targetTabId
    panes := st.panes.map fun p =>
      if p.tabId == targetTabId then { p with selectedPaths := leaked } else p }

/-- **Constructive Counterexample (Astra A01 — Cross-Tab / Cross-Account Selection Leak)**:
    Reading a window-global selection list during tab rebuild leaks Account 1's selected
    `"Report.pdf"` onto Account 2's same-named `"Report.pdf"` when switching to Tab 2. -/
theorem buggy_global_selection_leaks_across_tabs :
    let tabA : ExplorerTabPane := { tabId := 1, location := { accountId := 1, folderPath := "/" }, selectedPaths := ["Report.pdf"] }
    let tabB : ExplorerTabPane := { tabId := 2, location := { accountId := 2, folderPath := "/" }, selectedPaths := [] }
    let st0 : BuggyTabbedExplorerState :=
      { activeTabId := 1, panes := [tabA, tabB], globalSelectedPaths := ["Report.pdf"] }
    let st1 := buggyCrossTabRebuild st0 2 ["Report.pdf", "Budget.xlsx"]
    (st1.panes.find? (fun p => p.tabId == 2)).map (·.selectedPaths) = some ["Report.pdf"] := by
  decide

/-- Fixed pane-bound model: each `ExplorerTabPane` owns its own `selectedPaths`, and navigating
    to a new folder clears only that pane's selection. -/
structure SafeTabbedExplorerState where
  activeTabId : Nat
  panes       : List ExplorerTabPane
  deriving DecidableEq, Repr

def paneSelection (st : SafeTabbedExplorerState) (tabId : Nat) : List String :=
  match st.panes.find? (fun p => p.tabId == tabId) with
  | some p => p.selectedPaths
  | none   => []

inductive SafeTabOp where
  | switchTab (targetTabId : Nat)
  | setActiveSelection (paths : List String)
  | navigateActive (newLoc : ExplorerLocation)
  deriving DecidableEq, Repr

def stepSafeTabs (st : SafeTabbedExplorerState) (op : SafeTabOp) : SafeTabbedExplorerState :=
  match op with
  | .switchTab targetTabId =>
    { st with activeTabId := targetTabId }
  | .setActiveSelection paths =>
    { st with
      panes := st.panes.map fun p =>
        if p.tabId == st.activeTabId then { p with selectedPaths := paths } else p }
  | .navigateActive newLoc =>
    { st with
      panes := st.panes.map fun p =>
        if p.tabId == st.activeTabId then { p with location := newLoc, selectedPaths := [] } else p }

def runSafeTabs (st : SafeTabbedExplorerState) (ops : List SafeTabOp) : SafeTabbedExplorerState :=
  ops.foldl stepSafeTabs st

private theorem find?_map_preserve_other (panes : List ExplorerTabPane) (activeId otherId : Nat)
    (hNe : otherId ≠ activeId) (f : ExplorerTabPane → ExplorerTabPane)
    (hIdPres : ∀ p, (f p).tabId = p.tabId) :
    (panes.map fun p => if p.tabId == activeId then f p else p).find? (fun p => p.tabId == otherId) =
      panes.find? (fun p => p.tabId == otherId) := by
  induction panes with
  | nil => rfl
  | cons p ps ih =>
    simp only [List.map_cons, List.find?_cons]
    by_cases hAct : (p.tabId == activeId) = true
    · have hNotOther : (p.tabId == otherId) = false := by
        simp only [beq_iff_eq] at hAct
        simp only [beq_eq_false_iff_ne]
        omega
      have hNotOtherF : ((f p).tabId == otherId) = false := by
        rw [hIdPres p]
        exact hNotOther
      simp only [hAct, ↓reduceIte, hNotOther, hNotOtherF]
      exact ih
    · simp only [hAct, Bool.false_eq_true, ↓reduceIte]
      cases hOther : (p.tabId == otherId) with
      | true => rfl
      | false => exact ih

/-- **Non-Interference Theorem for Inactive Tabs**:
    No operation on the active tab can ever mutate any other tab pane's `selectedPaths`. -/
theorem safe_tab_ops_never_mutate_inactive_pane (st : SafeTabbedExplorerState) (op : SafeTabOp)
    (otherTabId : Nat) (hNe : otherTabId ≠ st.activeTabId) :
    paneSelection (stepSafeTabs st op) otherTabId = paneSelection st otherTabId := by
  cases op with
  | switchTab _ =>
    rfl
  | setActiveSelection paths =>
    unfold paneSelection stepSafeTabs
    dsimp only
    rw [find?_map_preserve_other st.panes st.activeTabId otherTabId hNe
      (fun p => { p with selectedPaths := paths }) (fun _ => rfl)]
  | navigateActive newLoc =>
    unfold paneSelection stepSafeTabs
    dsimp only
    rw [find?_map_preserve_other st.panes st.activeTabId otherTabId hNe
      (fun p => { p with location := newLoc, selectedPaths := [] }) (fun _ => rfl)]

/-- **Pane-Bound Selection Isolation & Preservation Theorem**:
    For ANY two distinct tabs (`tabA ≠ tabB`), ANY accounts/locations, and ANY selection `selA`:
    1. Selecting `selA` in `tabA` and switching to `tabB` leaves `tabB`'s selection empty (`[]`) — zero cross-account leak.
    2. Switching back to `tabA` restores `tabA`'s exact selection `selA`.
    3. Navigating `tabA` to a new folder `locA2` clears `tabA`'s selection to `[]` without affecting `tabB`. -/
theorem pane_bound_selection_isolated_and_preserved
    (tabA tabB : Nat) (hNe : tabA ≠ tabB)
    (locA locB locA2 : ExplorerLocation) (selA : List String) :
    let st0 : SafeTabbedExplorerState :=
      { activeTabId := tabA
        panes :=
          [ { tabId := tabA, location := locA, selectedPaths := [] }
          , { tabId := tabB, location := locB, selectedPaths := [] } ] }
    let stSelected := runSafeTabs st0 [.setActiveSelection selA]
    let stOnB      := runSafeTabs stSelected [.switchTab tabB]
    let stBackOnA  := runSafeTabs stOnB [.switchTab tabA]
    let stNavA     := runSafeTabs stBackOnA [.navigateActive locA2]
    paneSelection stOnB tabB = [] ∧
    paneSelection stBackOnA tabA = selA ∧
    paneSelection stNavA tabA = [] ∧
    paneSelection stNavA tabB = [] := by
  have hNeSym : tabB ≠ tabA := Ne.symm hNe
  simp [runSafeTabs, stepSafeTabs, paneSelection, hNe, hNeSym]

/-! ### 5.5 Keyboard Shortcut Focus Boundary (Astra A02) -/

inductive ExplorerFocusZone where
  | itemsList
  | folderTree
  | commandBarButton
  | searchBox
  | addressBox
  | inlineRenameEditor
  deriving DecidableEq, Repr

inductive ExplorerShortcutKind where
  | listItemMutation  -- Delete / F2 / Enter / Ctrl+X / Ctrl+C / Ctrl+A
  | folderPaste       -- Ctrl+V
  | globalNav         -- Ctrl+T / Ctrl+W / Ctrl+F / Ctrl+L / Alt+Arrows / F5
  deriving DecidableEq, Repr

def isTextInputZone : ExplorerFocusZone → Bool
  | .searchBox | .addressBox | .inlineRenameEditor => true
  | .itemsList | .folderTree | .commandBarButton   => false

/-- Buggy shortcut guard (Astra A02): checks only `!isTextInputZone focus`, misfiring
    `Delete` / `F2` / `Enter` onto selected list items while focus is in `folderTree` or `commandBarButton`! -/
def allowShortcutBuggyTextOnly (focus : ExplorerFocusZone) (vaultLocked : Bool)
    (kind : ExplorerShortcutKind) : Bool :=
  match kind with
  | .listItemMutation => !vaultLocked && !isTextInputZone focus
  | .folderPaste      => !vaultLocked && !isTextInputZone focus
  | .globalNav        => !vaultLocked && focus != .inlineRenameEditor

/-- Canonical scoped shortcut guard matching `VaultExplorerWindow.OnPreviewKeyDown`:
    - `listItemMutation`: strictly requires `!vaultLocked && focus == .itemsList`.
    - `folderPaste`: requires `!vaultLocked && !isTextInputZone focus`.
    - `globalNav`: requires `!vaultLocked && focus != .inlineRenameEditor`. -/
def allowShortcutSafe (focus : ExplorerFocusZone) (vaultLocked : Bool)
    (kind : ExplorerShortcutKind) : Bool :=
  match kind with
  | .listItemMutation => !vaultLocked && focus == .itemsList
  | .folderPaste      => !vaultLocked && !isTextInputZone focus
  | .globalNav        => !vaultLocked && focus != .inlineRenameEditor

/-- **Constructive Counterexample (Astra A02 — TextBox-Only Guard Misfire)**:
    A guard checking only `inTextBox` fires `listItemMutation` (`Delete` / `Enter` / `F2`) on
    selected list items while keyboard focus is on `folderTree` or `commandBarButton`, whereas
    `allowShortcutSafe` rejects both. -/
theorem buggy_text_only_guard_fires_delete_on_tree_focus :
    allowShortcutBuggyTextOnly .folderTree false .listItemMutation = true ∧
    allowShortcutBuggyTextOnly .commandBarButton false .listItemMutation = true ∧
    allowShortcutSafe .folderTree false .listItemMutation = false ∧
    allowShortcutSafe .commandBarButton false .listItemMutation = false := by
  decide

/-- **Scoped List Shortcut Safety Theorem**:
    1. `listItemMutation` is permitted iff `vaultLocked = false ∧ focus = .itemsList`.
    2. When `vaultLocked = true`, both `listItemMutation` and `folderPaste` are unconditionally blocked.
    3. In any text input zone (`searchBox`, `addressBox`, `inlineRenameEditor`), both
       `listItemMutation` and `folderPaste` are unconditionally blocked.
    4. In `folderTree` and `commandBarButton`, `listItemMutation` is unconditionally blocked. -/
theorem scoped_list_shortcut_safety (focus : ExplorerFocusZone) (vaultLocked : Bool) :
    (allowShortcutSafe focus vaultLocked .listItemMutation = true ↔
      vaultLocked = false ∧ focus = .itemsList) ∧
    (vaultLocked = true →
      allowShortcutSafe focus true .listItemMutation = false ∧
      allowShortcutSafe focus true .folderPaste = false) ∧
    (isTextInputZone focus = true →
      allowShortcutSafe focus vaultLocked .listItemMutation = false ∧
      allowShortcutSafe focus vaultLocked .folderPaste = false) ∧
    ((focus = .folderTree ∨ focus = .commandBarButton) →
      allowShortcutSafe focus vaultLocked .listItemMutation = false) := by
  cases focus <;> cases vaultLocked <;> decide

end AiFactory.Formal.UiVisualParityAndLayoutContract
