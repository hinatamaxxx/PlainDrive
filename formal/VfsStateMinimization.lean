/-!
# VfsStateMinimization — Dokan `PendingSave` & CloudFiles `PathMark` 1:1 Formal Models

Formally models the exact C# production state machines and proves:

- **Part A (Dokan `PendingSave` — `DokanUsbDriveProvider.cs:998-1034`)**:
  1. `invalid_legacy_states_eliminated` & `invalid_legacy_states_count_is_four` —
     Of the $2^3 = 8$ Cartesian `(sending, removed, wiped)` states, exactly 4 are valid
     (`queued`, `sending`, `retiredWhileSending`, `wiped`) and the 4 hazardous states
     (sending-while-wiped use-after-wipe, unwiped-removed memory leak, queued-wiped
     use-after-wipe) are unrepresentable by construction in `SaveStage`.
  2. `bisimulation_trace_equivalence` — Across arbitrary `ops : List SaveOp`, the valid
     3-flag machine and the 4-state `SaveStage` machine emit identical state views and
     `returnsBufferToWipe` Mealy outputs at every step.
  3. `wipe_responsibility_at_most_once` — From any `SaveStage` and any `ops : List SaveOp`,
     `returnsBufferToWipe = true` occurs at most once (`wipeCount ≤ 1`) and every wipe
     immediately lands in `.wiped` (never while `.sending`).
  4. `deferred_wipe_on_retire_during_send` — `[beginSending, retire, endSending]` defers
     buffer zeroing across `retire` while sending, then transfers single wipe ownership at
     `endSending`.
  5. `myhill_nerode_pairwise_distinguishable` & `myhill_nerode_lower_bound_ge_4` — Every
     pair of distinct `SaveStage` states is distinguishable (even purely by the 1-bit
     Mealy `returnsBufferToWipe` output alone), and no deterministic machine with `< 4`
     states can faithfully implement `SaveStage.queued`.

- **Part B (CloudFiles `PathMark` — `CloudFilesProvider.cs:45-70, 290-298`)**:
  6. `legacy_partial_rename_causes_drift` — Constructive counterexample showing split
     dictionaries can leave residual flags at `oldPath`.
  7. `moveFileState_exact_contract` & `moveFileState_subtree_relocation` — Modeling all
     9 `PathMark` flags, `MovesWithFile` (5 bits), non-case-only `newPath` `Unpinned`
     pre-clear, and `IsAtOrBelow` subtree OR-merge proves:
     (i) all 5 `MovesWithFile` bits are cleared at `oldPath`,
     (ii) the 4 worker-bound bits (`deletedWhileSending`, `renamedFolder`, `sending`,
          `keptCheck`) remain intact on `oldPath`,
     (iii) `newPath.unpinned` reflects only the moved source's `unpinned` while the
           other 4 `MovesWithFile` bits OR-merge into `newPath`, and
     (iv) all paths outside both subtrees are completely unchanged.
-/

namespace AiFactory.Formal.VfsStateMinimization

/-! ## Part A: Dokan `PendingSave` 1:1 State Machine (`DokanUsbDriveProvider.cs:998-1034`) -/

/-- Exact 4-state enum from C# `DokanUsbDriveProvider.SaveStage`. -/
inductive SaveStage where
  | queued
  | sending
  | retiredWhileSending
  | wiped
  deriving DecidableEq, Repr

/-- Exact 3 lifecycle methods of C# `DokanUsbDriveProvider.PendingSave`. -/
inductive SaveOp where
  | beginSending
  | retire
  | endSending
  deriving DecidableEq, Repr

/-- Observable scheduling and memory-ownership view of `PendingSave`. -/
structure SaveView where
  canStartSend       : Bool
  isRetired          : Bool
  bufferHeldInMemory : Bool
  deriving DecidableEq, Repr

/-- Legacy Cartesian-product representation (3 independent `Bool` flags = 8 states). -/
structure LegacySaveFlags where
  sending : Bool
  removed : Bool
  wiped   : Bool
  deriving DecidableEq, Repr

/-- Exact validity invariant for the 4 legal states of `LegacySaveFlags`:
    1. A wiped buffer cannot be sending and must be marked removed.
    2. A removed entry that is not currently sending must already be wiped (no memory leak). -/
def ValidLegacyFlags (f : LegacySaveFlags) : Prop :=
  (f.wiped = true → f.sending = false ∧ f.removed = true) ∧
  (f.removed = true ∧ f.sending = false → f.wiped = true)

instance (f : LegacySaveFlags) : Decidable (ValidLegacyFlags f) := by
  unfold ValidLegacyFlags
  infer_instance

/-- Quotient map from legacy 3-flag states into the 4-state `SaveStage` enum. -/
def toSaveStage (f : LegacySaveFlags) : Option SaveStage :=
  match f.sending, f.removed, f.wiped with
  | false, false, false => some .queued
  | true,  false, false => some .sending
  | true,  true,  false => some .retiredWhileSending
  | false, true,  true  => some .wiped
  | _,     _,     _     => none

/-- Canonical embedding of `SaveStage` into `LegacySaveFlags`. -/
def fromSaveStage : SaveStage → LegacySaveFlags
  | .queued              => { sending := false, removed := false, wiped := false }
  | .sending             => { sending := true,  removed := false, wiped := false }
  | .retiredWhileSending => { sending := true,  removed := true,  wiped := false }
  | .wiped               => { sending := false, removed := true,  wiped := true }

/-- All 8 Cartesian combinations of `LegacySaveFlags`. -/
def allLegacyFlags : List LegacySaveFlags :=
  [ { sending := false, removed := false, wiped := false } -- queued (valid)
  , { sending := true,  removed := false, wiped := false } -- sending (valid)
  , { sending := true,  removed := true,  wiped := false } -- retiredWhileSending (valid)
  , { sending := false, removed := true,  wiped := true  } -- wiped (valid)
  , { sending := true,  removed := false, wiped := true  } -- INVALID: sending use-after-wipe
  , { sending := true,  removed := true,  wiped := true  } -- INVALID: sending+removed use-after-wipe
  , { sending := false, removed := true,  wiped := false } -- INVALID: unwiped memory leak
  , { sending := false, removed := false, wiped := true  } -- INVALID: queued use-after-wipe
  ]

/-- State observation on `SaveStage` (`IsRetired => Stage >= RetiredWhileSending`). -/
def observeStage : SaveStage → SaveView
  | .queued              => { canStartSend := true,  isRetired := false, bufferHeldInMemory := true  }
  | .sending             => { canStartSend := false, isRetired := false, bufferHeldInMemory := true  }
  | .retiredWhileSending => { canStartSend := false, isRetired := true,  bufferHeldInMemory := true  }
  | .wiped               => { canStartSend := false, isRetired := true,  bufferHeldInMemory := false }

/-- State observation on `LegacySaveFlags`. -/
def observeLegacy (f : LegacySaveFlags) : SaveView :=
  { canStartSend       := !f.sending && !f.removed && !f.wiped
    isRetired          := f.removed
    bufferHeldInMemory := !f.wiped }

/-- Single-step transition on `SaveStage` returning `(nextStage, returnsBufferToWipe)`.
    Matches C# `BeginSending()` (guarded by `Stage == Queued`), `Retire()`, and `EndSending()`. -/
def stepStage (s : SaveStage) (op : SaveOp) : SaveStage × Bool :=
  match s, op with
  | .queued,              .beginSending => (.sending, false)
  | .sending,             .beginSending => (.sending, false)
  | .retiredWhileSending, .beginSending => (.retiredWhileSending, false)
  | .wiped,               .beginSending => (.wiped, false)
  | .queued,              .retire       => (.wiped, true)
  | .sending,             .retire       => (.retiredWhileSending, false)
  | .retiredWhileSending, .retire       => (.retiredWhileSending, false)
  | .wiped,               .retire       => (.wiped, false)
  | .queued,              .endSending   => (.queued, false)
  | .sending,             .endSending   => (.queued, false)
  | .retiredWhileSending, .endSending   => (.wiped, true)
  | .wiped,               .endSending   => (.wiped, false)

/-- Single-step transition on `LegacySaveFlags` returning `(nextFlags, returnsBufferToWipe)`. -/
def stepLegacy (f : LegacySaveFlags) (op : SaveOp) : LegacySaveFlags × Bool :=
  match op with
  | .beginSending =>
      if !f.sending && !f.removed && !f.wiped then
        ({ f with sending := true }, false)
      else
        (f, false)
  | .retire =>
      if f.sending && !f.removed && !f.wiped then
        ({ f with removed := true }, false)
      else if !f.sending && !f.removed && !f.wiped then
        ({ sending := false, removed := true, wiped := true }, true)
      else
        (f, false)
  | .endSending =>
      if f.sending && f.removed && !f.wiped then
        ({ sending := false, removed := true, wiped := true }, true)
      else if f.sending && !f.removed && !f.wiped then
        ({ f with sending := false }, false)
      else
        (f, false)

/-- Step output record combining the Mealy wipe-ownership bit and the resulting `SaveView`. -/
structure StepTraceItem where
  returnsBufferToWipe : Bool
  viewAfter           : SaveView
  deriving DecidableEq, Repr

/-- Full observable trace from `SaveStage`: initial view plus per-op `(returnsBufferToWipe, viewAfter)`. -/
def traceStageAux : SaveStage → List SaveOp → List StepTraceItem
  | _, []       => []
  | s, op :: os =>
      let (s', wipedNow) := stepStage s op
      { returnsBufferToWipe := wipedNow, viewAfter := observeStage s' } :: traceStageAux s' os

def observeTraceStage (s : SaveStage) (ops : List SaveOp) : SaveView × List StepTraceItem :=
  (observeStage s, traceStageAux s ops)

/-- Full observable trace from `LegacySaveFlags`. -/
def traceLegacyAux : LegacySaveFlags → List SaveOp → List StepTraceItem
  | _, []       => []
  | f, op :: os =>
      let (f', wipedNow) := stepLegacy f op
      { returnsBufferToWipe := wipedNow, viewAfter := observeLegacy f' } :: traceLegacyAux f' os

def observeTraceLegacy (f : LegacySaveFlags) (ops : List SaveOp) : SaveView × List StepTraceItem :=
  (observeLegacy f, traceLegacyAux f ops)

/-- Pure Mealy output trace (only the 1-bit `returnsBufferToWipe` per operation). -/
def mealyWipeTrace : SaveStage → List SaveOp → List Bool
  | _, []       => []
  | s, op :: os =>
      let (s', wipedNow) := stepStage s op
      wipedNow :: mealyWipeTrace s' os

/-- State after executing a sequence of operations. -/
def runStage (s : SaveStage) (ops : List SaveOp) : SaveStage :=
  ops.foldl (fun st op => (stepStage st op).1) s

/-- Total number of times `returnsBufferToWipe = true` is emitted along `ops`. -/
def wipeCount : SaveStage → List SaveOp → Nat
  | _, []       => 0
  | s, op :: os =>
      let (s', wipedNow) := stepStage s op
      (if wipedNow then 1 else 0) + wipeCount s' os

/-! ### Theorem 1: 4 Illegal Cartesian Flag States Eliminated by Construction -/

theorem toSaveStage_some_iff_valid (f : LegacySaveFlags) :
    (∃ s, toSaveStage f = some s) ↔ ValidLegacyFlags f := by
  cases f with
  | mk s r w =>
    cases s <;> cases r <;> cases w <;> simp [toSaveStage, ValidLegacyFlags]

theorem toSaveStage_fromSaveStage (s : SaveStage) :
    toSaveStage (fromSaveStage s) = some s := by
  cases s <;> rfl

theorem invalid_legacy_states_eliminated (f : LegacySaveFlags) :
    (toSaveStage f).isSome = true ↔ ValidLegacyFlags f := by
  cases f with
  | mk s r w =>
    cases s <;> cases r <;> cases w <;> simp [toSaveStage, ValidLegacyFlags]

theorem invalid_legacy_states_count_is_four :
    allLegacyFlags.length = 8 ∧
    (allLegacyFlags.filter (fun f => decide (¬ ValidLegacyFlags f))).length = 4 ∧
    (allLegacyFlags.filter (fun f => decide (ValidLegacyFlags f))).length = 4 := by
  decide

/-! ### Theorem 2: Bisimulation Equivalence Across Arbitrary `List SaveOp` -/

theorem observe_bisim (f : LegacySaveFlags) (s : SaveStage)
    (h : toSaveStage f = some s) :
    observeLegacy f = observeStage s := by
  cases f with
  | mk sending removed wiped =>
    cases sending <;> cases removed <;> cases wiped <;>
      simp [toSaveStage] at h <;> subst h <;> rfl

theorem step_bisim (f : LegacySaveFlags) (s : SaveStage) (op : SaveOp)
    (h : toSaveStage f = some s) :
    toSaveStage (stepLegacy f op).1 = some (stepStage s op).1 ∧
    (stepLegacy f op).2 = (stepStage s op).2 := by
  cases f with
  | mk sending removed wiped =>
    cases sending <;> cases removed <;> cases wiped <;>
      simp [toSaveStage] at h <;> subst h <;>
      cases op <;> exact ⟨rfl, rfl⟩

private theorem traceAux_bisim (ops : List SaveOp) :
    ∀ (f : LegacySaveFlags) (s : SaveStage),
      toSaveStage f = some s →
      traceLegacyAux f ops = traceStageAux s ops := by
  induction ops with
  | nil =>
    intro _ _ _
    rfl
  | cons op rest ih =>
    intro f s h
    have hStep := step_bisim f s op h
    have hObs := observe_bisim (stepLegacy f op).1 (stepStage s op).1 hStep.1
    simp [traceLegacyAux, traceStageAux, hStep.2, hObs,
      ih (stepLegacy f op).1 (stepStage s op).1 hStep.1]

theorem bisimulation_trace_equivalence (ops : List SaveOp) :
    ∀ (f : LegacySaveFlags) (s : SaveStage),
      toSaveStage f = some s →
      observeTraceLegacy f ops = observeTraceStage s ops := by
  intro f s h
  simp [observeTraceLegacy, observeTraceStage, observe_bisim f s h, traceAux_bisim ops f s h]

/-! ### Theorem 3: Single Wipe Ownership (At-Most-Once Zeroing & Zero Wipe While Sending) -/

theorem wiped_is_absorbing (op : SaveOp) :
    stepStage .wiped op = (.wiped, false) := by
  cases op <;> rfl

theorem wipe_emits_only_into_wiped (s : SaveStage) (op : SaveOp) :
    (stepStage s op).2 = true → (stepStage s op).1 = .wiped := by
  cases s <;> cases op <;> simp [stepStage]

theorem wipe_never_while_sending_next (s : SaveStage) (op : SaveOp) :
    (stepStage s op).2 = true → (stepStage s op).1 ≠ .sending := by
  intro h
  rw [wipe_emits_only_into_wiped s op h]
  decide

theorem wipeCount_from_wiped_is_zero (ops : List SaveOp) :
    wipeCount .wiped ops = 0 := by
  induction ops with
  | nil => rfl
  | cons op rest ih =>
    simp [wipeCount, wiped_is_absorbing op, ih]

/-- **Single Wipe Ownership Theorem (`wipe_responsibility_at_most_once`)**:
    Starting from ANY `SaveStage` and executing ANY sequence `ops : List SaveOp`:
    1. `returnsBufferToWipe = true` is emitted at most once (`wipeCount s ops ≤ 1`),
    2. Every step emitting `returnsBufferToWipe = true` transitions immediately to `.wiped`
       (never leaving a wiped buffer in `.sending` or `.queued`). -/
theorem wipe_responsibility_at_most_once (s : SaveStage) (ops : List SaveOp) :
    wipeCount s ops ≤ 1 ∧
    (∀ st op, (stepStage st op).2 = true → (stepStage st op).1 = .wiped) := by
  refine ⟨?_, wipe_emits_only_into_wiped⟩
  induction ops generalizing s with
  | nil =>
    simp [wipeCount]
  | cons op rest ih =>
    unfold wipeCount
    rcases hStep : stepStage s op with ⟨s', wipedNow⟩
    cases wipedNow with
    | false =>
      simpa [hStep] using ih s'
    | true =>
      have hNext : s' = .wiped := by
        have h := wipe_emits_only_into_wiped s op
        simp [hStep] at h
        exact h
      subst hNext
      simp [wipeCount_from_wiped_is_zero rest]

/-! ### Theorem 4: Deferred Wipe on Retire During Active Send -/

theorem deferred_wipe_on_retire_during_send :
    let (s1, w1) := stepStage .queued .beginSending
    let (s2, w2) := stepStage s1 .retire
    let (s3, w3) := stepStage s2 .endSending
    s1 = .sending ∧ w1 = false ∧ (observeStage s1).bufferHeldInMemory = true ∧
    s2 = .retiredWhileSending ∧ w2 = false ∧ (observeStage s2).bufferHeldInMemory = true ∧
    s3 = .wiped ∧ w3 = true ∧ (observeStage s3).bufferHeldInMemory = false ∧
    wipeCount .queued [.beginSending, .retire, .endSending] = 1 := by
  decide

/-! ### Theorem 5: Myhill–Nerode Minimality (Exact Lower Bound: ≥ 4 States) -/

/-- Even observing ONLY the 1-bit Mealy `returnsBufferToWipe` output sequence (without
    reading `SaveView`), every pair of distinct `SaveStage` values is distinguishable! -/
theorem myhill_nerode_mealy_pairwise_distinguishable (s₁ s₂ : SaveStage) (hne : s₁ ≠ s₂) :
    ∃ witness : List SaveOp, mealyWipeTrace s₁ witness ≠ mealyWipeTrace s₂ witness := by
  cases s₁ <;> cases s₂
  · exact absurd rfl hne
  · exact ⟨[.retire], by decide⟩
  · exact ⟨[.retire], by decide⟩
  · exact ⟨[.retire], by decide⟩
  · exact ⟨[.retire], by decide⟩
  · exact absurd rfl hne
  · exact ⟨[.endSending], by decide⟩
  · exact ⟨[.retire, .endSending], by decide⟩
  · exact ⟨[.retire], by decide⟩
  · exact ⟨[.endSending], by decide⟩
  · exact absurd rfl hne
  · exact ⟨[.endSending], by decide⟩
  · exact ⟨[.retire], by decide⟩
  · exact ⟨[.retire, .endSending], by decide⟩
  · exact ⟨[.endSending], by decide⟩
  · exact absurd rfl hne

/-- Full trace pairwise distinguishability (`observeTraceStage`). -/
theorem myhill_nerode_pairwise_distinguishable (s₁ s₂ : SaveStage) (hne : s₁ ≠ s₂) :
    ∃ witness : List SaveOp, observeTraceStage s₁ witness ≠ observeTraceStage s₂ witness := by
  obtain ⟨w, hw⟩ := myhill_nerode_mealy_pairwise_distinguishable s₁ s₂ hne
  refine ⟨w, ?_⟩
  intro hEq
  have hMap : (observeTraceStage s₁ w).2.map StepTraceItem.returnsBufferToWipe =
      (observeTraceStage s₂ w).2.map StepTraceItem.returnsBufferToWipe :=
    congrArg (fun p => p.2.map StepTraceItem.returnsBufferToWipe) hEq
  have hLink : ∀ st ops, (traceStageAux st ops).map StepTraceItem.returnsBufferToWipe = mealyWipeTrace st ops := by
    intro st ops
    induction ops generalizing st with
    | nil => rfl
    | cons op rest ih =>
      simp [traceStageAux, mealyWipeTrace, ih]
  simp only [observeTraceStage, hLink] at hMap
  exact hw hMap

/-- Any deterministic Mealy/Moore machine candidate implementing the `PendingSave` contract. -/
structure SaveMachine (Q : Type) where
  init    : Q
  step    : Q → SaveOp → Q × Bool
  observe : Q → SaveView

def SaveMachine.run {Q : Type} (M : SaveMachine Q) (q : Q) (ops : List SaveOp) : Q :=
  ops.foldl (fun st op => (M.step st op).1) q

def SaveMachine.traceAux {Q : Type} (M : SaveMachine Q) : Q → List SaveOp → List StepTraceItem
  | _, []       => []
  | q, op :: os =>
      let (q', w) := M.step q op
      { returnsBufferToWipe := w, viewAfter := M.observe q' } :: M.traceAux q' os

def SaveMachine.observeTrace {Q : Type} (M : SaveMachine Q) (q : Q) (ops : List SaveOp) :
    SaveView × List StepTraceItem :=
  (M.observe q, M.traceAux q ops)

private theorem traceStageAux_append (s : SaveStage) (u v : List SaveOp) :
    (traceStageAux s (u ++ v)).drop u.length = traceStageAux (runStage s u) v := by
  induction u generalizing s with
  | nil => rfl
  | cons op rest ih =>
    simp [traceStageAux, runStage, ih]

private theorem SaveMachine.traceAux_append {Q : Type} (M : SaveMachine Q)
    (q : Q) (u v : List SaveOp) :
    (M.traceAux q (u ++ v)).drop u.length = M.traceAux (M.run q u) v := by
  induction u generalizing q with
  | nil => rfl
  | cons op rest ih =>
    simp [SaveMachine.traceAux, SaveMachine.run, ih]

/-- `M` faithfully implements the `PendingSave` contract if from `M.init` it emits the exact
    same Mealy+Moore observation trace as `SaveStage.queued` for every `ops : List SaveOp`. -/
def SaveMachine.Faithful {Q : Type} (M : SaveMachine Q) : Prop :=
  ∀ ops : List SaveOp, M.observeTrace M.init ops = observeTraceStage .queued ops

/-- Canonical reaching traces for each of the 4 `SaveStage` states from `.queued`. -/
def reachTrace : SaveStage → List SaveOp
  | .queued              => []
  | .sending             => [.beginSending]
  | .retiredWhileSending => [.beginSending, .retire]
  | .wiped               => [.retire]

theorem runStage_reachTrace (s : SaveStage) :
    runStage .queued (reachTrace s) = s := by
  cases s <;> rfl

private theorem faithful_traceAux_from_reached {Q : Type} (M : SaveMachine Q)
    (hF : M.Faithful) (s : SaveStage) (w : List SaveOp) :
    M.traceAux (M.run M.init (reachTrace s)) w = traceStageAux s w := by
  have hAll := congrArg (fun p => p.2.drop (reachTrace s).length) (hF (reachTrace s ++ w))
  simp only [SaveMachine.observeTrace, observeTraceStage] at hAll
  rw [M.traceAux_append, traceStageAux_append, runStage_reachTrace] at hAll
  exact hAll

theorem faithful_embeds_four_distinct_states {Q : Type} (M : SaveMachine Q)
    (hF : M.Faithful) :
    ∀ s₁ s₂ : SaveStage,
      M.run M.init (reachTrace s₁) = M.run M.init (reachTrace s₂) → s₁ = s₂ := by
  intro s₁ s₂ hEq
  by_cases h : s₁ = s₂
  · exact h
  · obtain ⟨w, hw⟩ := myhill_nerode_mealy_pairwise_distinguishable s₁ s₂ h
    have h1 := faithful_traceAux_from_reached M hF s₁ w
    have h2 := faithful_traceAux_from_reached M hF s₂ w
    rw [hEq] at h1
    have hTrEq : traceStageAux s₁ w = traceStageAux s₂ w := h1.symm.trans h2
    have hLink : ∀ st ops, (traceStageAux st ops).map StepTraceItem.returnsBufferToWipe = mealyWipeTrace st ops := by
      intro st ops
      induction ops generalizing st with
      | nil => rfl
      | cons op rest ih => simp [traceStageAux, mealyWipeTrace, ih]
    have hMealy := congrArg (List.map StepTraceItem.returnsBufferToWipe) hTrEq
    rw [hLink, hLink] at hMealy
    exact absurd hMealy hw

private theorem no_injective_saveStage_to_fin_lt_4 (n : Nat) (hn : n < 4)
    (f : SaveStage → Fin n) (hinj : ∀ s₁ s₂, f s₁ = f s₂ → s₁ = s₂) : False := by
  have h12 : (f .queued).val ≠ (f .sending).val := by
    intro h; exact SaveStage.noConfusion (hinj .queued .sending (Fin.ext h))
  have h13 : (f .queued).val ≠ (f .retiredWhileSending).val := by
    intro h; exact SaveStage.noConfusion (hinj .queued .retiredWhileSending (Fin.ext h))
  have h14 : (f .queued).val ≠ (f .wiped).val := by
    intro h; exact SaveStage.noConfusion (hinj .queued .wiped (Fin.ext h))
  have h23 : (f .sending).val ≠ (f .retiredWhileSending).val := by
    intro h; exact SaveStage.noConfusion (hinj .sending .retiredWhileSending (Fin.ext h))
  have h24 : (f .sending).val ≠ (f .wiped).val := by
    intro h; exact SaveStage.noConfusion (hinj .sending .wiped (Fin.ext h))
  have h34 : (f .retiredWhileSending).val ≠ (f .wiped).val := by
    intro h; exact SaveStage.noConfusion (hinj .retiredWhileSending .wiped (Fin.ext h))
  have b1 := (f .queued).isLt
  have b2 := (f .sending).isLt
  have b3 := (f .retiredWhileSending).isLt
  have b4 := (f .wiped).isLt
  omega

/-- **Myhill–Nerode Exact Lower Bound**:
    No deterministic machine with fewer than 4 states (`Fin n`, `n < 4`) can faithfully
    implement the real C# `PendingSave` contract. -/
theorem myhill_nerode_lower_bound_ge_4 (n : Nat) (hn : n < 4) :
    ¬ ∃ M : SaveMachine (Fin n), M.Faithful := by
  intro ⟨M, hF⟩
  exact no_injective_saveStage_to_fin_lt_4 n hn
    (fun s => M.run M.init (reachTrace s))
    (faithful_embeds_four_distinct_states M hF)

/-! ## Part B: CloudFiles 9-Bit `PathMark` & `MoveFileState` (`CloudFilesProvider.cs:45-70, 290-298`) -/

/-- Path represented as exact directory/file segments (`["vault", "dir", "a.txt"]`). -/
abbrev VfsPath := List String

/-- Exact 9-bit `PathMark` flags from `CloudFilesProvider.cs:45-70`.
    First 5 bits = `MovesWithFile`; last 4 bits = worker/lifecycle bits staying at `oldPath`. -/
structure PathMarks where
  pending             : Bool -- 1   (MovesWithFile)
  retry               : Bool -- 2   (MovesWithFile)
  changedElsewhere    : Bool -- 4   (MovesWithFile)
  changedWhileSending : Bool -- 8   (MovesWithFile)
  unpinned            : Bool -- 16  (MovesWithFile)
  deletedWhileSending : Bool -- 32  (EndsWithFile, stays with in-flight worker on oldPath)
  renamedFolder       : Bool -- 64  (EndsWithFile, stays with rename completion on oldPath)
  sending             : Bool -- 128 (worker-owned)
  keptCheck           : Bool -- 256 (worker-owned)
  deriving DecidableEq, Repr

def emptyMarks : PathMarks :=
  { pending := false, retry := false, changedElsewhere := false,
    changedWhileSending := false, unpinned := false,
    deletedWhileSending := false, renamedFolder := false,
    sending := false, keptCheck := false }

/-- Exact C# `PathMark.MovesWithFile = Pending | Retry | ChangedElsewhere | ChangedWhileSending | Unpinned`. -/
def movesWithFileMask : PathMarks :=
  { pending := true, retry := true, changedElsewhere := true,
    changedWhileSending := true, unpinned := true,
    deletedWhileSending := false, renamedFolder := false,
    sending := false, keptCheck := false }

def unpinnedMask : PathMarks :=
  { emptyMarks with unpinned := true }

/-- Bitwise AND of two `PathMarks` words. -/
def andMarks (a b : PathMarks) : PathMarks :=
  { pending             := a.pending && b.pending
    retry               := a.retry && b.retry
    changedElsewhere    := a.changedElsewhere && b.changedElsewhere
    changedWhileSending := a.changedWhileSending && b.changedWhileSending
    unpinned            := a.unpinned && b.unpinned
    deletedWhileSending := a.deletedWhileSending && b.deletedWhileSending
    renamedFolder       := a.renamedFolder && b.renamedFolder
    sending             := a.sending && b.sending
    keptCheck           := a.keptCheck && b.keptCheck }

/-- Bitwise OR of two `PathMarks` words (`_marks.Set(path, bits)`). -/
def orMarks (a b : PathMarks) : PathMarks :=
  { pending             := a.pending || b.pending
    retry               := a.retry || b.retry
    changedElsewhere    := a.changedElsewhere || b.changedElsewhere
    changedWhileSending := a.changedWhileSending || b.changedWhileSending
    unpinned            := a.unpinned || b.unpinned
    deletedWhileSending := a.deletedWhileSending || b.deletedWhileSending
    renamedFolder       := a.renamedFolder || b.renamedFolder
    sending             := a.sending || b.sending
    keptCheck           := a.keptCheck || b.keptCheck }

/-- Bitwise difference `a & ~mask` (`clearMarks`). -/
def clearMarks (a mask : PathMarks) : PathMarks :=
  { pending             := a.pending && !mask.pending
    retry               := a.retry && !mask.retry
    changedElsewhere    := a.changedElsewhere && !mask.changedElsewhere
    changedWhileSending := a.changedWhileSending && !mask.changedWhileSending
    unpinned            := a.unpinned && !mask.unpinned
    deletedWhileSending := a.deletedWhileSending && !mask.deletedWhileSending
    renamedFolder       := a.renamedFolder && !mask.renamedFolder
    sending             := a.sending && !mask.sending
    keptCheck           := a.keptCheck && !mask.keptCheck }

/-- Atomic `_marks.Take(path, mask)`: returns `(takenBits, remainingBits)`. -/
def takeMarks (a mask : PathMarks) : PathMarks × PathMarks :=
  (andMarks a mask, clearMarks a mask)

/-- `IsAtOrBelow(p, root)`: `p == root` or `p` is a strict descendant `root ++ rel`. -/
def isAtOrBelow (p root : VfsPath) : Bool :=
  root.isPrefixOf p

theorem isAtOrBelow_self (p : VfsPath) : isAtOrBelow p p = true := by
  unfold isAtOrBelow
  induction p with
  | nil => rfl
  | cons x xs ih => simp [List.isPrefixOf, ih]

theorem isAtOrBelow_append (root rel : VfsPath) :
    isAtOrBelow (root ++ rel) root = true := by
  unfold isAtOrBelow
  induction root with
  | nil => rfl
  | cons x xs ih => simp [ih]

theorem drop_append_self (pre suf : VfsPath) :
    (pre ++ suf).drop pre.length = suf := by
  induction pre with
  | nil => rfl
  | cons x xs ih => simp [ih]

theorem isAtOrBelow_of_eq (p q : VfsPath) (h : p = q) : isAtOrBelow p q = true := by
  subst h; exact isAtOrBelow_self p

theorem ne_of_not_isAtOrBelow {p q : VfsPath} (h : isAtOrBelow p q = false) : p ≠ q := by
  intro heq
  rw [isAtOrBelow_of_eq p q heq] at h
  exact Bool.noConfusion h

theorem not_isAtOrBelow_append_of_disjoint {a b rel : VfsPath}
    (hDisj : isAtOrBelow a b = false ∧ isAtOrBelow b a = false) :
    isAtOrBelow (a ++ rel) b = false := by
  cases h : isAtOrBelow (a ++ rel) b with
  | false => rfl
  | true =>
    exfalso
    have hPre : b <+: a ++ rel := List.isPrefixOf_iff_prefix.mp h
    rcases hPre with ⟨t, ht⟩
    have hCases : (a <+: b) ∨ (b <+: a) := by
      have hLen : a.length ≤ b.length ∨ b.length ≤ a.length := Nat.le_total a.length b.length
      rcases hLen with hle | hle
      · left
        have hTake := congrArg (List.take a.length) ht
        rw [List.take_left, List.take_append_of_le_length hle] at hTake
        refine ⟨b.drop a.length, ?_⟩
        calc a ++ b.drop a.length
            = b.take a.length ++ b.drop a.length := by rw [hTake]
          _ = b := List.take_append_drop _ _
      · right
        have hTake := congrArg (List.take b.length) ht
        rw [List.take_left, List.take_append_of_le_length hle] at hTake
        refine ⟨a.drop b.length, ?_⟩
        calc b ++ a.drop b.length
            = a.take b.length ++ a.drop b.length := by rw [← hTake]
          _ = a := List.take_append_drop _ _
    rcases hCases with hba | hab
    · have := List.isPrefixOf_iff_prefix.mpr hba
      rw [show isAtOrBelow b a = a.isPrefixOf b from rfl, this] at hDisj
      exact Bool.noConfusion hDisj.2
    · have := List.isPrefixOf_iff_prefix.mpr hab
      rw [show isAtOrBelow a b = b.isPrefixOf a from rfl, this] at hDisj
      exact Bool.noConfusion hDisj.1

/-- Legacy split store: 7 independent `VfsPath → Bool` dictionaries before unification. -/
structure LegacySevenMaps where
  pending             : VfsPath → Bool
  retry               : VfsPath → Bool
  changedElsewhere    : VfsPath → Bool
  changedWhileSending : VfsPath → Bool
  unpinned            : VfsPath → Bool
  deletedWhileSending : VfsPath → Bool
  renamedFolder       : VfsPath → Bool

def LegacySevenMaps.readAt (m : LegacySevenMaps) (p : VfsPath) : PathMarks :=
  { pending             := m.pending p
    retry               := m.retry p
    changedElsewhere    := m.changedElsewhere p
    changedWhileSending := m.changedWhileSending p
    unpinned            := m.unpinned p
    deletedWhileSending := m.deletedWhileSending p
    renamedFolder       := m.renamedFolder p
    sending             := false
    keptCheck           := false }

private def moveSingleBoolMap (m : VfsPath → Bool) (oldPath newPath : VfsPath) : VfsPath → Bool :=
  fun p =>
    if p == newPath then m oldPath
    else if p == oldPath then false
    else m p

/-- Buggy legacy rename where one dictionary (`retry`) is omitted mid-refactor. -/
def legacyBuggyRenameOmitRetry (m : LegacySevenMaps) (oldPath newPath : VfsPath) : LegacySevenMaps :=
  { pending             := moveSingleBoolMap m.pending oldPath newPath
    retry               := m.retry
    changedElsewhere    := moveSingleBoolMap m.changedElsewhere oldPath newPath
    changedWhileSending := moveSingleBoolMap m.changedWhileSending oldPath newPath
    unpinned            := moveSingleBoolMap m.unpinned oldPath newPath
    deletedWhileSending := moveSingleBoolMap m.deletedWhileSending oldPath newPath
    renamedFolder       := moveSingleBoolMap m.renamedFolder oldPath newPath }

/-- Counterexample: legacy 7-dictionary rename leaves `retry` stranded at `oldPath`. -/
theorem legacy_partial_rename_causes_drift :
    ∃ (m : LegacySevenMaps) (oldPath newPath : VfsPath),
      oldPath ≠ newPath ∧
      andMarks ((legacyBuggyRenameOmitRetry m oldPath newPath).readAt oldPath) movesWithFileMask ≠ emptyMarks ∧
      (legacyBuggyRenameOmitRetry m oldPath newPath).readAt newPath ≠ m.readAt oldPath := by
  let oldP : VfsPath := ["vault", "a.txt"]
  let newP : VfsPath := ["vault", "b.txt"]
  let m : LegacySevenMaps :=
    { pending             := fun p => p == oldP
      retry               := fun p => p == oldP
      changedElsewhere    := fun _ => false
      changedWhileSending := fun _ => false
      unpinned            := fun p => p == oldP
      deletedWhileSending := fun _ => false
      renamedFolder       := fun _ => false }
  refine ⟨m, oldP, newP, by decide, ?_, ?_⟩
  · intro h
    have hRetry := congrArg PathMarks.retry h
    simp [legacyBuggyRenameOmitRetry, LegacySevenMaps.readAt, andMarks, movesWithFileMask, emptyMarks, m, oldP] at hRetry
  · intro h
    have hRetry := congrArg PathMarks.retry h
    simp [legacyBuggyRenameOmitRetry, LegacySevenMaps.readAt, m, oldP, newP] at hRetry

/-- Unified single-dictionary store `VfsPath → PathMarks` (`_marks`). -/
abbrev UnifiedPathMarkStore := VfsPath → PathMarks

/-- Exact 1:1 model of C# `CloudFilesProvider.MoveFileState(oldPath, newPath, caseOnlyRename)`:
    1. If `oldPath == newPath` (Ordinal equal): no-op.
    2. If `!caseOnlyRename`: `_marks.Take(newPath, PathMark.Unpinned)` clears prior `unpinned`.
    3. For every path `src` with `IsAtOrBelow(src, oldPath)`: takes ONLY `MovesWithFile` (5 bits),
       leaving worker-bound bits (`deletedWhileSending`, `renamedFolder`, `sending`, `keptCheck`)
       on `src`, and OR-merges (`_marks.Set`) those 5 bits into `newPath ++ src.drop oldPath.length`. -/
def moveFileState (store : UnifiedPathMarkStore) (oldPath newPath : VfsPath)
    (caseOnlyRename : Bool) : UnifiedPathMarkStore :=
  if oldPath == newPath then
    store
  else
    let s1 : UnifiedPathMarkStore :=
      if !caseOnlyRename then
        fun p => if p == newPath then clearMarks (store p) unpinnedMask else store p
      else
        store
    fun p =>
      let base :=
        if isAtOrBelow p oldPath then
          (takeMarks (s1 p) movesWithFileMask).2
        else
          s1 p
      if isAtOrBelow p newPath then
        let src := oldPath ++ p.drop newPath.length
        orMarks base (takeMarks (s1 src) movesWithFileMask).1
      else
        base

theorem moveFileState_same_path_noop (store : UnifiedPathMarkStore) (p : VfsPath) (c : Bool) :
    moveFileState store p p c = store := by
  simp [moveFileState]

/-- **Exact Contract Theorem (`moveFileState_exact_contract`)**:
    For any non-case-only move (`caseOnlyRename = false`) between disjoint paths
    (`¬ IsAtOrBelow(oldPath, newPath)` and `¬ IsAtOrBelow(newPath, oldPath)`, which covers
    every distinct sibling file move and every non-nested folder move):
    1. All 5 `MovesWithFile` bits on `oldPath` are cleared (`false`) — zero residual drift.
    2. All 4 worker-bound bits (`deletedWhileSending`, `renamedFolder`, `sending`, `keptCheck`)
       on `oldPath` are preserved verbatim — active workers are never corrupted.
    3. On `newPath`, `unpinned` equals strictly `(store oldPath).unpinned` (stale `unpinned`
       of any replaced file at `newPath` was cleared first!), the other 4 `MovesWithFile` bits
       are OR-merged (`existing || moved`), and `newPath`'s 4 worker bits are preserved.
    4. Every path `p` outside both subtrees (`¬ IsAtOrBelow(p, oldPath) ∧ ¬ IsAtOrBelow(p, newPath)`)
       is completely untouched. -/
theorem moveFileState_exact_contract
    (store : UnifiedPathMarkStore) (oldPath newPath : VfsPath)
    (hDisj : isAtOrBelow oldPath newPath = false ∧ isAtOrBelow newPath oldPath = false) :
    let store' := moveFileState store oldPath newPath false
    -- (1) All 5 MovesWithFile bits cleared on oldPath
    andMarks (store' oldPath) movesWithFileMask = emptyMarks ∧
    -- (2) All 4 worker-bound bits preserved on oldPath
    (store' oldPath).deletedWhileSending = (store oldPath).deletedWhileSending ∧
    (store' oldPath).renamedFolder       = (store oldPath).renamedFolder ∧
    (store' oldPath).sending             = (store oldPath).sending ∧
    (store' oldPath).keptCheck           = (store oldPath).keptCheck ∧
    -- (3) newPath: unpinned reflects ONLY moved source; other 4 MovesWithFile bits OR-merged; worker bits preserved
    (store' newPath).unpinned            = (store oldPath).unpinned ∧
    (store' newPath).pending             = ((store newPath).pending || (store oldPath).pending) ∧
    (store' newPath).retry               = ((store newPath).retry || (store oldPath).retry) ∧
    (store' newPath).changedElsewhere    = ((store newPath).changedElsewhere || (store oldPath).changedElsewhere) ∧
    (store' newPath).changedWhileSending = ((store newPath).changedWhileSending || (store oldPath).changedWhileSending) ∧
    (store' newPath).deletedWhileSending = (store newPath).deletedWhileSending ∧
    (store' newPath).renamedFolder       = (store newPath).renamedFolder ∧
    (store' newPath).sending             = (store newPath).sending ∧
    (store' newPath).keptCheck           = (store newPath).keptCheck ∧
    -- (4) Unrelated paths outside both subtrees are completely unchanged
    (∀ p : VfsPath, isAtOrBelow p oldPath = false → isAtOrBelow p newPath = false → store' p = store p) := by
  have hNe : oldPath ≠ newPath := ne_of_not_isAtOrBelow hDisj.1
  have hBeq : (oldPath == newPath) = false := beq_false_of_ne hNe
  have hOldAtOld : isAtOrBelow oldPath oldPath = true := isAtOrBelow_self oldPath
  have hNewAtNew : isAtOrBelow newPath newPath = true := isAtOrBelow_self newPath
  have hDropNew : newPath.drop newPath.length = [] := by simp
  dsimp only
  have hOldVal : moveFileState store oldPath newPath false oldPath =
      clearMarks (store oldPath) movesWithFileMask := by
    simp [moveFileState, hBeq, hNe, hOldAtOld, hDisj.1, takeMarks]
  have hNewVal : moveFileState store oldPath newPath false newPath =
      orMarks (clearMarks (store newPath) unpinnedMask) (andMarks (store oldPath) movesWithFileMask) := by
    simp [moveFileState, hBeq, hNe, hDisj.2, hNewAtNew, hDropNew, takeMarks]
  refine ⟨?_, ?_, ?_, ?_, ?_, ?_, ?_, ?_, ?_, ?_, ?_, ?_, ?_, ?_, ?_⟩
  · rw [hOldVal]; cases store oldPath; simp [andMarks, clearMarks, movesWithFileMask, emptyMarks]
  · rw [hOldVal]; cases store oldPath; simp [clearMarks, movesWithFileMask]
  · rw [hOldVal]; cases store oldPath; simp [clearMarks, movesWithFileMask]
  · rw [hOldVal]; cases store oldPath; simp [clearMarks, movesWithFileMask]
  · rw [hOldVal]; cases store oldPath; simp [clearMarks, movesWithFileMask]
  · rw [hNewVal]; cases store newPath; cases store oldPath; simp [orMarks, clearMarks, andMarks, unpinnedMask, movesWithFileMask, emptyMarks]
  · rw [hNewVal]; cases store newPath; cases store oldPath; simp [orMarks, clearMarks, andMarks, unpinnedMask, movesWithFileMask, emptyMarks]
  · rw [hNewVal]; cases store newPath; cases store oldPath; simp [orMarks, clearMarks, andMarks, unpinnedMask, movesWithFileMask, emptyMarks]
  · rw [hNewVal]; cases store newPath; cases store oldPath; simp [orMarks, clearMarks, andMarks, unpinnedMask, movesWithFileMask, emptyMarks]
  · rw [hNewVal]; cases store newPath; cases store oldPath; simp [orMarks, clearMarks, andMarks, unpinnedMask, movesWithFileMask, emptyMarks]
  · rw [hNewVal]; cases store newPath; cases store oldPath; simp [orMarks, clearMarks, andMarks, unpinnedMask, movesWithFileMask, emptyMarks]
  · rw [hNewVal]; cases store newPath; cases store oldPath; simp [orMarks, clearMarks, andMarks, unpinnedMask, movesWithFileMask, emptyMarks]
  · rw [hNewVal]; cases store newPath; cases store oldPath; simp [orMarks, clearMarks, andMarks, unpinnedMask, movesWithFileMask, emptyMarks]
  · rw [hNewVal]; cases store newPath; cases store oldPath; simp [orMarks, clearMarks, andMarks, unpinnedMask, movesWithFileMask, emptyMarks]
  · intro p hpOld hpNew
    have hpNeNew : p ≠ newPath := ne_of_not_isAtOrBelow hpNew
    simp [moveFileState, hBeq, hpOld, hpNew, hpNeNew]

/-- **Subtree Relocation Theorem (`moveFileState_subtree_relocation`)**:
    For any strict descendant `rel ≠ []` under a moved folder `oldPath`, `moveFileState`
    strips the 5 `MovesWithFile` bits from `oldPath ++ rel` (preserving worker bits) and
    OR-merges them into `newPath ++ rel`. -/
theorem moveFileState_subtree_relocation
    (store : UnifiedPathMarkStore) (oldPath newPath rel : VfsPath)
    (hRelNonEmpty : rel ≠ [])
    (hDisj : isAtOrBelow oldPath newPath = false ∧ isAtOrBelow newPath oldPath = false) :
    let store' := moveFileState store oldPath newPath false
    let src := oldPath ++ rel
    let dst := newPath ++ rel
    store' src = clearMarks (store src) movesWithFileMask ∧
    store' dst = orMarks (store dst) (andMarks (store src) movesWithFileMask) := by
  have hNe : oldPath ≠ newPath := ne_of_not_isAtOrBelow hDisj.1
  have hBeq : (oldPath == newPath) = false := beq_false_of_ne hNe
  have hSrcAtOld : isAtOrBelow (oldPath ++ rel) oldPath = true := isAtOrBelow_append oldPath rel
  have hSrcNotAtNew : isAtOrBelow (oldPath ++ rel) newPath = false :=
    not_isAtOrBelow_append_of_disjoint hDisj
  have hDstAtNew : isAtOrBelow (newPath ++ rel) newPath = true := isAtOrBelow_append newPath rel
  have hDstNotAtOld : isAtOrBelow (newPath ++ rel) oldPath = false :=
    not_isAtOrBelow_append_of_disjoint ⟨hDisj.2, hDisj.1⟩
  have hSrcNeNew : oldPath ++ rel ≠ newPath := ne_of_not_isAtOrBelow hSrcNotAtNew
  have hDropDst : (newPath ++ rel).drop newPath.length = rel := drop_append_self newPath rel
  dsimp only
  constructor
  · simp [moveFileState, hBeq, hSrcAtOld, hSrcNotAtNew, hSrcNeNew, takeMarks]
  · simp [moveFileState, hBeq, hDstAtNew, hDstNotAtOld, hRelNonEmpty, hDropDst, hSrcNeNew, takeMarks]

/-- Case-only rename (`caseOnlyRename = true`) preserves existing `unpinned` on `newPath`
    before OR-merging `oldPath`'s `MovesWithFile` bits. -/
theorem moveFileState_case_only_preserves_unpinned
    (store : UnifiedPathMarkStore) (oldPath newPath : VfsPath)
    (hDisj : isAtOrBelow oldPath newPath = false ∧ isAtOrBelow newPath oldPath = false) :
    (moveFileState store oldPath newPath true newPath).unpinned =
      ((store newPath).unpinned || (store oldPath).unpinned) := by
  have hBeq : (oldPath == newPath) = false := beq_false_of_ne (ne_of_not_isAtOrBelow hDisj.1)
  have hDropNew : newPath.drop newPath.length = [] := by simp
  simp [moveFileState, hBeq, hDisj.2, isAtOrBelow_self, hDropNew, takeMarks, orMarks, andMarks, movesWithFileMask]

end AiFactory.Formal.VfsStateMinimization
