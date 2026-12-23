/-!
# DokanIntervalAndEpoch — Interval Measure Field Deletion & 512-Generation History Compression

Formally proves:

- **Part A (`DokanUsbDriveProvider.cs` — `WriteSession` Interval Measure & Contiguous Head)**:
  1. `disjoint_intervals_sum_le_window` — Any sorted, pairwise-disjoint list of half-open intervals
     contained within `[S, S + M]` has total length `≤ M`, proving `_reorderBufferedBytes` is
     mathematically redundant when bounded by window width `M`.
  2. `contiguous_end_derived_from_head` — For any normalized (sorted, non-empty, coalesced) list
     of written ranges, the maximal contiguous written prefix `[0, n)` from offset `0` equals
     `match ranges with | (0, e) :: _ => e | _ => 0`, proving `_ramWrittenEnd` can be deleted
     without changing any observable behavior.

- **Part B (`NativeVault.Directories.cs` — 512-Generation Forget Queue Compression & Registration Fence)**:
  3. `oldest_forget_derived_identity` — In the bounded FIFO forget queue (max length `W = 512`),
     every non-empty queue satisfies `oldest = G - history.length + 1` and
     `gen + 1 < oldest ↔ G - gen > history.length`, proving `_oldestForget` is 100% derivable
     from `(_directoryGeneration, _forgets.Count)` and can be deleted.
  4. `compressed_history_zero_missed_invalidation` — Whenever an infinite exact forget log marks a
     path as touched since `gen`, the 512-entry compressed window ALSO returns `true` (zero false
     negatives / 100% sound invalidation).
  5. `late_tryForget_preserves_newer_registration` — A delayed `TryForget(path, snapshotReg)`
     never removes a directory entry registered at `reg' > snapshotReg`.
-/

namespace AiFactory.Formal.DokanIntervalAndEpoch

/-! ## Part A: `Dokan WriteSession` Interval Measure & Contiguous Prefix Derivation -/

/-- Predicate: `intervals` is a sorted list of pairwise-disjoint half-open intervals `[s, e)`
    all contained inside `[lo, hi]`. -/
def SortedDisjointInWindow : Nat → Nat → List (Nat × Nat) → Prop
  | lo, hi, [] => lo ≤ hi
  | lo, hi, (s, e) :: rest =>
      lo ≤ s ∧ s ≤ e ∧ e ≤ hi ∧ SortedDisjointInWindow e hi rest

/-- Total byte length covered by a list of half-open intervals `[s, e)`. -/
def intervalLengthSum : List (Nat × Nat) → Nat
  | [] => 0
  | (s, e) :: rest => (e - s) + intervalLengthSum rest

private theorem disjoint_intervals_sum_le_span (lo hi : Nat) (intervals : List (Nat × Nat))
    (h : SortedDisjointInWindow lo hi intervals) :
    intervalLengthSum intervals ≤ hi - lo := by
  induction intervals generalizing lo with
  | nil =>
    simp [intervalLengthSum]
  | cons iv rest ih =>
    rcases iv with ⟨s, e⟩
    rcases h with ⟨hLoS, hSE, hEHi, hRest⟩
    have hRec := ih e hRest
    simp only [intervalLengthSum]
    omega

/-- **Interval Measure Redundancy Theorem (`_reorderBufferedBytes` Deletion Proof)**:
    Whenever sorted, pairwise-disjoint reorder buffer chunks all lie within `[S, S + M]`,
    their total byte count is unconditionally bounded by `M`. -/
theorem disjoint_intervals_sum_le_window (S M : Nat) (intervals : List (Nat × Nat))
    (h : SortedDisjointInWindow S (S + M) intervals) :
    intervalLengthSum intervals ≤ M := by
  have hSpan := disjoint_intervals_sum_le_span S (S + M) intervals h
  omega

/-- Predicate: `ranges` is normalized — every interval is non-empty (`s < e`), sorted, and
    coalesced (strictly separated: `e₁ < s₂`, with no adjacent/overlapping ranges left unmerged). -/
def NormalizedFrom : Nat → List (Nat × Nat) → Prop
  | _, [] => True
  | minStart, (s, e) :: rest =>
      minStart ≤ s ∧ s < e ∧ NormalizedFrom (e + 1) rest

def NormalizedRanges (ranges : List (Nat × Nat)) : Prop :=
  NormalizedFrom 0 ranges

/-- Whether every byte offset `x < n` is covered by at least one interval in `ranges`. -/
def CoveredPrefix (ranges : List (Nat × Nat)) (n : Nat) : Prop :=
  ∀ x, x < n → ∃ iv ∈ ranges, iv.1 ≤ x ∧ x < iv.2

/-- Derived contiguous written end directly from the head of `_ramWrittenRanges`
    (eliminating the mutable `_ramWrittenEnd` shadow field). -/
def derivedContiguousEnd (ranges : List (Nat × Nat)) : Nat :=
  match ranges with
  | (0, e) :: _ => e
  | _           => 0

private theorem normalizedFrom_lower_bound (minStart : Nat) (ranges : List (Nat × Nat))
    (h : NormalizedFrom minStart ranges) :
    ∀ iv ∈ ranges, minStart ≤ iv.1 := by
  induction ranges generalizing minStart with
  | nil => intro _ hm; simp at hm
  | cons head rest ih =>
    rcases head with ⟨s, e⟩
    rcases h with ⟨hMin, hSE, hRest⟩
    intro iv hm
    simp only [List.mem_cons] at hm
    rcases hm with rfl | hTail
    · exact hMin
    · have hRec := ih (e + 1) hRest iv hTail
      omega

/-- **Contiguous Head Derivation Theorem (`_ramWrittenEnd` Deletion Proof)**:
    For any normalized range list `ranges`, `derivedContiguousEnd ranges` is the EXACT supremum
    of all covered prefixes `[0, n)`:
    1. `[0, derivedContiguousEnd ranges)` is completely covered;
    2. Every covered prefix `[0, n)` satisfies `n ≤ derivedContiguousEnd ranges`. -/
theorem contiguous_end_derived_from_head (ranges : List (Nat × Nat))
    (hNorm : NormalizedRanges ranges) :
    CoveredPrefix ranges (derivedContiguousEnd ranges) ∧
    ∀ n, CoveredPrefix ranges n → n ≤ derivedContiguousEnd ranges := by
  cases ranges with
  | nil =>
    constructor
    · intro x hx; simp [derivedContiguousEnd] at hx
    · intro n hn
      cases n with
      | zero => simp [derivedContiguousEnd]
      | succ k =>
        obtain ⟨iv, hMem, _⟩ := hn 0 (Nat.zero_lt_succ k)
        simp at hMem
  | cons head rest =>
    rcases head with ⟨s, e⟩
    rcases hNorm with ⟨_, hSE, hRest⟩
    cases s with
    | zero =>
      simp only [derivedContiguousEnd]
      constructor
      · intro x hx
        exact ⟨(0, e), by simp, Nat.zero_le x, hx⟩
      · intro n hn
        by_cases hle : n ≤ e
        · exact hle
        · exfalso
          have hLt : e < n := by omega
          obtain ⟨iv, hMem, hIv1, hIv2⟩ := hn e hLt
          simp only [List.mem_cons] at hMem
          rcases hMem with rfl | hTail
          · omega
          · have hBound := normalizedFrom_lower_bound (e + 1) rest hRest iv hTail
            omega
    | succ s' =>
      simp only [derivedContiguousEnd]
      constructor
      · intro x hx; omega
      · intro n hn
        cases n with
        | zero => omega
        | succ k =>
          exfalso
          obtain ⟨iv, hMem, hIv1, _⟩ := hn 0 (Nat.zero_lt_succ k)
          simp only [List.mem_cons] at hMem
          rcases hMem with rfl | hTail
          · omega
          · have hBound := normalizedFrom_lower_bound (e + 1) rest hRest iv hTail
            omega

/-! ## Part B: `NativeVault.DirectoryTable` 512-Generation History Compression & `_oldestForget` Deletion -/

/-- Exact queue capacity `NativeVault.DirectoryTable.MaxForgets = 512`. -/
def maxForgets : Nat := 512

/-- Path represented as directory segments (`[]` = vault root `""`, which invalidates all paths). -/
abbrev DirPath := List String

/-- Exact prefix match matching C# `forgotten.Length == 0 || path == forgotten || path.StartsWith(forgotten + "/")`. -/
def pathTouches (forgotten target : DirPath) : Bool :=
  forgotten.isPrefixOf target

/-- One recorded forget event `(generation, path)`. -/
structure ForgetRecord where
  gen  : Nat
  path : DirPath
  deriving DecidableEq, Repr

/-- Combined shadow model carrying BOTH the unbounded exact history `fullHistory`
    and the 512-entry compressed FIFO window `window` + legacy `oldestForget`. -/
structure ForgetTableState where
  currentGen   : Nat
  fullHistory  : List ForgetRecord   -- oldest-first, exact unbounded log
  window       : List ForgetRecord   -- oldest-first, length ≤ maxForgets
  oldestForget : Option Nat          -- legacy `_oldestForget` (none = long.MaxValue)
  deriving DecidableEq, Repr

def initialForgetTable : ForgetTableState :=
  { currentGen   := 0
    fullHistory  := []
    window       := []
    oldestForget := none }

/-- Single `Forget(path)` transition matching `NativeVault.Directories.cs:186-191`. -/
def stepForget (s : ForgetTableState) (path : DirPath) : ForgetTableState :=
  let nextGen := s.currentGen + 1
  let entry : ForgetRecord := { gen := nextGen, path := path }
  let newFull := s.fullHistory ++ [entry]
  let pushed := s.window ++ [entry]
  if pushed.length > maxForgets then
    match pushed with
    | [] => s
    | head :: tail =>
        { currentGen   := nextGen
          fullHistory  := newFull
          window       := tail
          oldestForget := some (head.gen + 1) }
  else
    { currentGen   := nextGen
      fullHistory  := newFull
      window       := pushed
      oldestForget := match s.oldestForget with
                      | none   => some nextGen
                      | some o => some o }

def runForgets (s : ForgetTableState) (paths : List DirPath) : ForgetTableState :=
  paths.foldl stepForget s

/-- Exact unbounded oracle: did ANY forget with `r.gen > gen` touch `target`? -/
def touchedSinceExact (s : ForgetTableState) (gen : Nat) (target : DirPath) : Bool :=
  s.fullHistory.any (fun r => decide (r.gen > gen) && pathTouches r.path target)

/-- Legacy compressed `TouchedSince` using `_oldestForget` (`NativeVault.Directories.cs:151-158`). -/
def touchedSinceLegacy (s : ForgetTableState) (gen : Nat) (target : DirPath) : Bool :=
  if s.currentGen == gen then
    false
  else
    match s.oldestForget with
    | none   => false
    | some o =>
        if gen + 1 < o then
          true
        else
          s.window.any (fun r => decide (r.gen > gen) && pathTouches r.path target)

/-- Simplified compressed `TouchedSince` with `_oldestForget` DELETED:
    derives overflow purely from `s.currentGen - gen > s.window.length`. -/
def touchedSinceDerived (s : ForgetTableState) (gen : Nat) (target : DirPath) : Bool :=
  if s.currentGen == gen then
    false
  else if s.currentGen - gen > s.window.length then
    true
  else
    s.window.any (fun r => decide (r.gen > gen) && pathTouches r.path target)

/-- Predicate asserting that `rs` has strictly consecutive generations `start, start+1, ...`. -/
def ConsecutiveGens : Nat → List ForgetRecord → Prop
  | _, [] => True
  | start, r :: rest => r.gen = start ∧ ConsecutiveGens (start + 1) rest

private theorem consecutiveGens_append (start : Nat) (rs : List ForgetRecord) (e : ForgetRecord)
    (h : ConsecutiveGens start rs) (he : e.gen = start + rs.length) :
    ConsecutiveGens start (rs ++ [e]) := by
  induction rs generalizing start with
  | nil =>
    simp [ConsecutiveGens] at he ⊢
    exact he
  | cons head tail ih =>
    rcases h with ⟨hHead, hTail⟩
    simp only [List.cons_append, ConsecutiveGens]
    refine ⟨hHead, ih (start + 1) hTail ?_⟩
    simp only [List.length_cons] at he
    omega

/-- Inductive invariant relating `currentGen`, `fullHistory`, `window`, and `oldestForget`. -/
structure ForgetTableInvariant (s : ForgetTableState) : Prop where
  windowLenLeCap  : s.window.length ≤ maxForgets
  windowLenLeGen  : s.window.length ≤ s.currentGen
  emptyIffZero    : s.window = [] ↔ s.currentGen = 0
  oldestFormula   : ∀ o, s.oldestForget = some o →
                      s.window.length > 0 ∧ o = s.currentGen - s.window.length + 1
  oldestSomeIff   : s.oldestForget.isSome = true ↔ s.currentGen > 0
  consecutiveWin  : ConsecutiveGens (s.currentGen - s.window.length + 1) s.window
  fullGenBound    : ∀ r ∈ s.fullHistory, r.gen ≤ s.currentGen
  windowCoversTop : ∀ r ∈ s.fullHistory,
                      r.gen > s.currentGen - s.window.length → r ∈ s.window

theorem initialForgetTable_invariant : ForgetTableInvariant initialForgetTable := by
  refine ⟨by decide, by decide, by simp [initialForgetTable], ?_, ?_, ?_, ?_, ?_⟩
  · intro o h; simp [initialForgetTable] at h
  · simp [initialForgetTable]
  · simp [initialForgetTable, ConsecutiveGens]
  · intro r hr; simp [initialForgetTable] at hr
  · intro r hr; simp [initialForgetTable] at hr

theorem stepForget_preserves_invariant (s : ForgetTableState) (path : DirPath)
    (inv : ForgetTableInvariant s) : ForgetTableInvariant (stepForget s path) := by
  unfold stepForget
  dsimp only
  have hPushedLen : (s.window ++ [({ gen := s.currentGen + 1, path := path } : ForgetRecord)]).length = s.window.length + 1 := by
    simp
  have hWinLeGen := inv.windowLenLeGen
  have hWinLeCap := inv.windowLenLeCap
  have hPushedConsec :
      ConsecutiveGens (s.currentGen - s.window.length + 1)
        (s.window ++ [({ gen := s.currentGen + 1, path := path } : ForgetRecord)]) := by
    apply consecutiveGens_append _ s.window { gen := s.currentGen + 1, path := path } inv.consecutiveWin
    dsimp only; omega
  by_cases hOver : (s.window ++ [({ gen := s.currentGen + 1, path := path } : ForgetRecord)]).length > maxForgets
  · simp only [hOver, ↓reduceIte]
    cases hw : s.window with
    | nil =>
      rw [hw] at hOver
      simp [maxForgets] at hOver
    | cons h t =>
      rw [hw] at hPushedConsec hPushedLen hWinLeGen hWinLeCap hOver
      simp only [List.cons_append] at hPushedConsec ⊢
      rcases hPushedConsec with ⟨hHeadGen, hTailConsec⟩
      have hWinEqCap : (h :: t).length = maxForgets := by omega
      have hTailLen : (t ++ [({ gen := s.currentGen + 1, path := path } : ForgetRecord)]).length = maxForgets := by
        simp only [List.length_cons] at hWinEqCap
        simp; omega
      have hCapPos : maxForgets > 0 := by decide
      refine ⟨?_, ?_, ?_, ?_, ?_, ?_, ?_, ?_⟩
      · dsimp only; omega
      · dsimp only; omega
      · dsimp only; constructor <;> intro hEq <;> simp at hEq
      · intro o ho
        dsimp only at ho ⊢
        simp only [Option.some.injEq] at ho
        constructor <;> omega
      · simp
      · dsimp only
        have hStartEq : s.currentGen - (h :: t).length + 1 + 1 =
            (s.currentGen + 1) - (t ++ [({ gen := s.currentGen + 1, path := path } : ForgetRecord)]).length + 1 := by
          omega
        rw [← hStartEq]
        exact hTailConsec
      · intro r hr
        dsimp only at hr ⊢
        simp only [List.mem_append, List.mem_singleton] at hr
        rcases hr with hOld | rfl
        · have := inv.fullGenBound r hOld; omega
        · exact Nat.le_refl _
      · intro r hr hGt
        dsimp only at hr hGt ⊢
        simp only [List.mem_append, List.mem_singleton] at hr
        rcases hr with hOld | rfl
        · have hInWin : r ∈ s.window := inv.windowCoversTop r hOld (by rw [hw]; omega)
          rw [hw] at hInWin
          simp only [List.mem_cons] at hInWin
          rcases hInWin with rfl | hInT
          · omega
          · exact List.mem_append_left _ hInT
        · exact List.mem_append_right _ (by simp)
  · simp only [hOver, ↓reduceIte]
    have hLeCap : (s.window ++ [({ gen := s.currentGen + 1, path := path } : ForgetRecord)]).length ≤ maxForgets := by omega
    have hLeGen : (s.window ++ [({ gen := s.currentGen + 1, path := path } : ForgetRecord)]).length ≤ s.currentGen + 1 := by omega
    refine ⟨hLeCap, hLeGen, ?_, ?_, ?_, ?_, ?_, ?_⟩
    · dsimp only
      constructor
      · intro hNil; simp at hNil
      · intro hZ; omega
    · intro o ho
      dsimp only at ho ⊢
      cases hOld : s.oldestForget with
      | none =>
        simp only [hOld, Option.some.injEq] at ho
        have hZero : s.currentGen = 0 := by
          cases hg : s.currentGen with
          | zero => rfl
          | succ k =>
            have hSome := inv.oldestSomeIff.mpr (by rw [hg]; exact Nat.zero_lt_succ k)
            simp [hOld] at hSome
        have hWinEmpty : s.window = [] := inv.emptyIffZero.mpr hZero
        have hLen1 : (s.window ++ [({ gen := s.currentGen + 1, path := path } : ForgetRecord)]).length = 1 := by
          simp [hWinEmpty]
        constructor <;> omega
      | some o0 =>
        simp only [hOld, Option.some.injEq] at ho
        have ⟨hPos, hEq⟩ := inv.oldestFormula o0 hOld
        constructor <;> omega
    · dsimp only; cases hOld : s.oldestForget <;> simp
    · dsimp only
      have hStartEq : (s.currentGen + 1) - (s.window ++ [({ gen := s.currentGen + 1, path := path } : ForgetRecord)]).length + 1 =
          s.currentGen - s.window.length + 1 := by omega
      rw [hStartEq]
      exact hPushedConsec
    · intro r hr
      dsimp only at hr ⊢
      simp only [List.mem_append, List.mem_singleton] at hr
      rcases hr with hOld | rfl
      · have := inv.fullGenBound r hOld; omega
      · exact Nat.le_refl _
    · intro r hr hGt
      dsimp only at hr hGt ⊢
      simp only [List.mem_append, List.mem_singleton] at hr
      rcases hr with hOld | rfl
      · have hInWin : r ∈ s.window := inv.windowCoversTop r hOld (by omega)
        exact List.mem_append_left _ hInWin
      · exact List.mem_append_right _ (by simp)

theorem runForgets_preserves_invariant (paths : List DirPath) :
    ∀ s, ForgetTableInvariant s → ForgetTableInvariant (runForgets s paths) := by
  induction paths with
  | nil => intro s inv; exact inv
  | cons p rest ih =>
    intro s inv
    exact ih (stepForget s p) (stepForget_preserves_invariant s p inv)

/-! ### Theorem 3: `_oldestForget` Derived Identity (`oldest_forget_derived_identity`) -/

/-- For EVERY reachable state after any sequence of `Forget` calls:
    1. When `window` is non-empty, `oldestForget = some (G - window.length + 1)` identically,
       and `gen + 1 < oldest ↔ G - gen > window.length` (for every `gen ≤ G`).
    2. `touchedSinceDerived` (with `_oldestForget` completely deleted) is 100% behaviorally
       identical to `touchedSinceLegacy` for every `gen ≤ G` and every `target`! -/
theorem oldest_forget_derived_identity (paths : List DirPath) (gen : Nat) (target : DirPath)
    (hGenLe : gen ≤ (runForgets initialForgetTable paths).currentGen) :
    let st := runForgets initialForgetTable paths
    (∀ o, st.oldestForget = some o →
      o = st.currentGen - st.window.length + 1 ∧
      (gen + 1 < o ↔ st.currentGen - gen > st.window.length)) ∧
    touchedSinceDerived st gen target = touchedSinceLegacy st gen target := by
  dsimp only
  have inv : ForgetTableInvariant (runForgets initialForgetTable paths) :=
    runForgets_preserves_invariant paths initialForgetTable initialForgetTable_invariant
  have hWinLeGen := inv.windowLenLeGen
  constructor
  · intro o ho
    have ⟨hPos, hEq⟩ := inv.oldestFormula o ho
    refine ⟨hEq, ?_⟩
    omega
  · unfold touchedSinceDerived touchedSinceLegacy
    by_cases hEqG : (runForgets initialForgetTable paths).currentGen = gen
    · simp [hEqG]
    · have hBeqF : ((runForgets initialForgetTable paths).currentGen == gen) = false := beq_false_of_ne hEqG
      simp only [hBeqF, Bool.false_eq_true, ↓reduceIte]
      cases hOld : (runForgets initialForgetTable paths).oldestForget with
      | none =>
        have hGenZero : (runForgets initialForgetTable paths).currentGen = 0 := by
          cases hg : (runForgets initialForgetTable paths).currentGen with
          | zero => rfl
          | succ k =>
            have hSome := inv.oldestSomeIff.mpr (by rw [hg]; exact Nat.zero_lt_succ k)
            simp [hOld] at hSome
        omega
      | some o =>
        have ⟨hPos, hEq⟩ := inv.oldestFormula o hOld
        by_cases hOver : (runForgets initialForgetTable paths).currentGen - gen >
            (runForgets initialForgetTable paths).window.length
        · have hLt : gen + 1 < o := by omega
          simp [hOver, hLt]
        · have hNotLt : ¬ (gen + 1 < o) := by omega
          simp [hOver, hNotLt]

/-! ### Theorem 4: Zero False Negatives in 512-Entry Compressed History -/

/-- **Soundness of 512-Generation History Compression**:
    Whenever the unbounded exact log `fullHistory` records ANY forget since `gen` touching `target`
    (`touchedSinceExact = true`), the 512-entry compressed `touchedSinceDerived` ALSO returns `true`
    (0% missed invalidations!). -/
theorem compressed_history_zero_missed_invalidation
    (paths : List DirPath) (gen : Nat) (target : DirPath)
    (hExact : touchedSinceExact (runForgets initialForgetTable paths) gen target = true) :
    touchedSinceDerived (runForgets initialForgetTable paths) gen target = true := by
  have inv : ForgetTableInvariant (runForgets initialForgetTable paths) :=
    runForgets_preserves_invariant paths initialForgetTable initialForgetTable_invariant
  unfold touchedSinceExact at hExact
  obtain ⟨r, hrMem, hrCond⟩ := List.any_eq_true.mp hExact
  simp only [Bool.and_eq_true, decide_eq_true_eq] at hrCond
  rcases hrCond with ⟨hrGtGen, hrTouch⟩
  have hrLeCur : r.gen ≤ (runForgets initialForgetTable paths).currentGen := inv.fullGenBound r hrMem
  have hNeGen : (runForgets initialForgetTable paths).currentGen ≠ gen := by omega
  have hBeqF : ((runForgets initialForgetTable paths).currentGen == gen) = false := beq_false_of_ne hNeGen
  unfold touchedSinceDerived
  simp only [hBeqF, Bool.false_eq_true, ↓reduceIte]
  by_cases hOver : (runForgets initialForgetTable paths).currentGen - gen >
      (runForgets initialForgetTable paths).window.length
  · simp [hOver]
  · simp only [hOver, ↓reduceIte]
    have hrGtFloor : r.gen > (runForgets initialForgetTable paths).currentGen -
        (runForgets initialForgetTable paths).window.length := by
      have := inv.windowLenLeGen
      omega
    have hrInWin : r ∈ (runForgets initialForgetTable paths).window := inv.windowCoversTop r hrMem hrGtFloor
    exact List.any_eq_true.mpr ⟨r, hrInWin, by simp [hrGtGen, hrTouch]⟩

/-! ### Theorem 5: Late `TryForget` Registration Fence (`late_tryForget_preserves_newer_registration`) -/

/-- Registry entry mapping a directory path to its cached `(dirId, registrationSeq)`. -/
abbrev RegCache := DirPath → Option (Nat × Nat)

/-- Exact model of `NativeVault.DirectoryTable.TryForget(missingPath, snapshotReg)`:
    drops cached entries at or below `missingPath` ONLY if their registration number `≤ snapshotReg`. -/
def tryForget (cache : RegCache) (missingPath : DirPath) (snapshotReg : Nat) : RegCache :=
  fun p =>
    match cache p with
    | none => none
    | some (dirId, regSeq) =>
        if pathTouches missingPath p && decide (regSeq ≤ snapshotReg) then
          none
        else
          some (dirId, regSeq)

/-- **Late Failure Never Undoes Newer Registration**:
    If `targetPath` was registered at `reg' > snapshotReg`, a delayed `tryForget` from an earlier
    resolution (`snapshotReg`) preserves `(dirId, reg')` untouched. -/
theorem late_tryForget_preserves_newer_registration
    (cache : RegCache) (missingPath targetPath : DirPath)
    (snapshotReg dirId reg' : Nat)
    (hEntry : cache targetPath = some (dirId, reg'))
    (hNewer : reg' > snapshotReg) :
    tryForget cache missingPath snapshotReg targetPath = some (dirId, reg') := by
  unfold tryForget
  have hNotLe : ¬ (reg' ≤ snapshotReg) := by omega
  simp [hEntry, hNotLe]

end AiFactory.Formal.DokanIntervalAndEpoch
