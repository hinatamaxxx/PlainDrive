/-!
# UiStateQuotientAndAntiBloat — UI State Minimization, Independence Lower Bounds & Anti-Bloat Optimality

Formally proves:

1. **Redundant UI Bool Field Elimination**:
   - `band_additive_redundant` (`_bandAdditive` deletion proof).
   - `create_account_init_redundant` (`_createAccountInitialized` deletion proof).

2. **Exact Minimal UI State Enums (1:1 Bound to C# via `bindings.json`)**:
   - `StoreUpdateStage` (3 states: `idle`, `checking`, `installing`):
     `naive_nested_guard_blocks_install`, `split_core_allows_check_then_install`,
     `storeUpdateStage_lower_bound_ge_3`.
   - `AuthFlowStage` (5 states: `idle`, `pickingJson`, `verifyingClient`, `signingIn`, `signInRetryable`):
     `authFlowStage_eliminates_11_invalid_states` (11 of 16 Cartesian bool states eliminated),
     `authFlowStage_lower_bound_ge_5`.
   - `DriveVaultsStage` (3 states: `idle`, `searching`, `importing`):
     `driveVaultsStage_lower_bound_ge_3`.
   - `direct_launch_eliminates_setup_prompt_stage` (`v1.1.9`):
     proves that direct main-window launch collapses startup prompt Myhill–Nerode quotient
     to cardinality `1`, proving the legacy 3-state `SetupPromptStage` has `StateSlack 1 3 = 2`
     ghost/bloat states and is eliminated cleanly.

3. **Meta-Theorems on Independent Concurrency & Global Anti-Bloat Optimality**:
   - `independent_guards_exponential_lower_bound (n : Nat)`:
     Any state machine faithfully representing `n` mutually independent concurrent operations
     (which must NOT block one another) requires at least `2^n` distinct states — proving
     mathematically WHERE collapsing flags into a single enum causes under-implementation bugs!
   - `anti_bloat_unique_global_optimum`:
     Given a specification with Myhill–Nerode minimal quotient cardinality `M`:
     - `|S| < M` → `¬ Faithful` (under-implementation bug guaranteed),
     - `|S| > M` → `StateSlack (|S| - M) ≥ 1` (ghost/redundant bloat states guaranteed),
     - `|S| = M` ↔ `Faithful ∧ ZeroStateSlack` (the unique global optimum: zero bugs, zero bloat!).
   - `essential_branches_zero_dead_code`:
     When every branch of a finite decision table is essential (`BranchEssential`), altering
     any single branch produces a concrete counterexample input (zero dead/over-engineered branches).
-/

namespace AiFactory.Formal.UiStateQuotientAndAntiBloat

/-! ## Section 1: Redundant UI Bool Field Deletions -/

/-- **`_bandAdditive` Deletion Theorem**:
    Whenever `add = false → keep = []`, the boolean flag `add` is 100% redundant in
    `if add then inside || keep.contains r else inside`. -/
theorem band_additive_redundant {α : Type} [BEq α] (add inside : Bool) (keep : List α) (r : α)
    (hInv : add = false → keep = []) :
    (if add then inside || keep.contains r else inside) = (inside || keep.contains r) := by
  cases add with
  | true  => rfl
  | false =>
    have hEmpty := hInv rfl
    subst hEmpty
    simp

/-- **`_createAccountInitialized` Deletion Theorem**:
    Whenever `init = false → key.isNone`, the guard `!init || key.isNone` reduces identically
    to `key.isNone`. -/
theorem create_account_init_redundant {α : Type} (init : Bool) (key : Option α)
    (hInv : init = false → key.isNone = true) :
    (!init || key.isNone) = key.isNone := by
  cases init with
  | true  => simp
  | false =>
    have hNone := hInv rfl
    simp [hNone]

/-! ## Section 2: `StoreUpdateStage` (3 States) — Nested Guard Bug vs `InstallCore` Split -/

inductive StoreUpdateStage where
  | idle
  | checking
  | installing
  deriving DecidableEq, Repr

/-- Buggy nested guard: `CheckAndPromptAsync` sets stage to `.checking` and then calls
    `InstallAsync`, which checks `if stage != .idle return false`, self-blocking installation! -/
def tryInstallNaive (stage : StoreUpdateStage) : StoreUpdateStage × Bool :=
  if stage != .idle then (stage, false)
  else (.installing, true)

/-- Fixed split architecture: `InstallCoreAsync` is entered from `.checking` (after update found)
    or `.idle` (direct click), transitioning cleanly to `.installing`. -/
def tryInstallSplitCore (stage : StoreUpdateStage) : StoreUpdateStage × Bool :=
  match stage with
  | .idle       => (.installing, true)
  | .checking   => (.installing, true)
  | .installing => (.installing, false)

theorem naive_nested_guard_blocks_install :
    tryInstallNaive .checking = (.checking, false) := rfl

theorem split_core_allows_check_then_install :
    tryInstallSplitCore .checking = (.installing, true) ∧
    tryInstallSplitCore .installing = (.installing, false) := by
  decide

/-- Observable view of `StoreUpdateStage` (`isChecking`, `isInstalling`). -/
def observeStoreUpdate : StoreUpdateStage → Bool × Bool
  | .idle       => (false, false)
  | .checking   => (true,  false)
  | .installing => (false, true)

theorem storeUpdateStage_lower_bound_ge_3 (n : Nat) (hn : n < 3) :
    ¬ ∃ (enc : StoreUpdateStage → Fin n) (obs : Fin n → Bool × Bool),
        ∀ s, obs (enc s) = observeStoreUpdate s := by
  intro ⟨enc, obs, hOk⟩
  have h12 : (enc .idle).val ≠ (enc .checking).val := by
    intro h
    have hEq := congrArg obs (Fin.ext h)
    rw [hOk .idle, hOk .checking] at hEq
    exact absurd hEq (by decide)
  have h13 : (enc .idle).val ≠ (enc .installing).val := by
    intro h
    have hEq := congrArg obs (Fin.ext h)
    rw [hOk .idle, hOk .installing] at hEq
    exact absurd hEq (by decide)
  have h23 : (enc .checking).val ≠ (enc .installing).val := by
    intro h
    have hEq := congrArg obs (Fin.ext h)
    rw [hOk .checking, hOk .installing] at hEq
    exact absurd hEq (by decide)
  have b1 := (enc .idle).isLt
  have b2 := (enc .checking).isLt
  have b3 := (enc .installing).isLt
  omega

/-! ## Section 3: `AuthFlowStage` (5 States) — Eliminates 11 of 16 Bool Product States -/

inductive AuthFlowStage where
  | idle
  | pickingJson
  | verifyingClient
  | signingIn
  | signInRetryable
  deriving DecidableEq, Repr

/-- Legacy 4-boolean Cartesian product (`2^4 = 16` states). -/
structure LegacyAuthBools where
  pickingJson     : Bool
  verifyingClient : Bool
  signingIn       : Bool
  signInRetryable : Bool
  deriving DecidableEq, Repr

def toAuthFlowStage (b : LegacyAuthBools) : Option AuthFlowStage :=
  match b.pickingJson, b.verifyingClient, b.signingIn, b.signInRetryable with
  | false, false, false, false => some .idle
  | true,  false, false, false => some .pickingJson
  | false, true,  false, false => some .verifyingClient
  | false, false, true,  false => some .signingIn
  | false, false, true,  true  => some .signInRetryable
  | _,     _,     _,     _     => none

def fromAuthFlowStage : AuthFlowStage → LegacyAuthBools
  | .idle            => { pickingJson := false, verifyingClient := false, signingIn := false, signInRetryable := false }
  | .pickingJson     => { pickingJson := true,  verifyingClient := false, signingIn := false, signInRetryable := false }
  | .verifyingClient => { pickingJson := false, verifyingClient := true,  signingIn := false, signInRetryable := false }
  | .signingIn       => { pickingJson := false, verifyingClient := false, signingIn := true,  signInRetryable := false }
  | .signInRetryable => { pickingJson := false, verifyingClient := false, signingIn := true,  signInRetryable := true  }

def allLegacyAuthBools : List LegacyAuthBools :=
  [false, true].flatMap fun p =>
    [false, true].flatMap fun v =>
      [false, true].flatMap fun s =>
        [false, true].map fun r =>
          { pickingJson := p, verifyingClient := v, signingIn := s, signInRetryable := r }

/-- Exactly 5 of the 16 Cartesian 4-bool states are legal; 11 impossible states are eliminated
    at the type level by `AuthFlowStage`. -/
theorem authFlowStage_eliminates_11_invalid_states :
    allLegacyAuthBools.length = 16 ∧
    (allLegacyAuthBools.filter (fun b => (toAuthFlowStage b).isSome)).length = 5 ∧
    (allLegacyAuthBools.filter (fun b => (toAuthFlowStage b).isNone)).length = 11 := by
  decide

theorem authFlowStage_lower_bound_ge_5 (n : Nat) (hn : n < 5) :
    ¬ ∃ (enc : AuthFlowStage → Fin n) (obs : Fin n → LegacyAuthBools),
        ∀ s, obs (enc s) = fromAuthFlowStage s := by
  intro ⟨enc, obs, hOk⟩
  have hNe : ∀ s₁ s₂ : AuthFlowStage, s₁ ≠ s₂ → (enc s₁).val ≠ (enc s₂).val := by
    intro s₁ s₂ hne hEq
    have hO := congrArg obs (Fin.ext hEq)
    rw [hOk s₁, hOk s₂] at hO
    cases s₁ <;> cases s₂ <;> first | exact absurd rfl hne | exact absurd hO (by decide)
  have h12 := hNe .idle .pickingJson (by decide)
  have h13 := hNe .idle .verifyingClient (by decide)
  have h14 := hNe .idle .signingIn (by decide)
  have h15 := hNe .idle .signInRetryable (by decide)
  have h23 := hNe .pickingJson .verifyingClient (by decide)
  have h24 := hNe .pickingJson .signingIn (by decide)
  have h25 := hNe .pickingJson .signInRetryable (by decide)
  have h34 := hNe .verifyingClient .signingIn (by decide)
  have h35 := hNe .verifyingClient .signInRetryable (by decide)
  have h45 := hNe .signingIn .signInRetryable (by decide)
  have b1 := (enc .idle).isLt
  have b2 := (enc .pickingJson).isLt
  have b3 := (enc .verifyingClient).isLt
  have b4 := (enc .signingIn).isLt
  have b5 := (enc .signInRetryable).isLt
  omega

/-! ## Section 4: `DriveVaultsStage` (3 States) Minimality -/

inductive DriveVaultsStage where
  | idle
  | searching
  | importing
  deriving DecidableEq, Repr

def observeDriveVaults : DriveVaultsStage → Bool × Bool
  | .idle      => (false, false)
  | .searching => (true,  false)
  | .importing => (false, true)

theorem driveVaultsStage_lower_bound_ge_3 (n : Nat) (hn : n < 3) :
    ¬ ∃ (enc : DriveVaultsStage → Fin n) (obs : Fin n → Bool × Bool),
        ∀ s, obs (enc s) = observeDriveVaults s := by
  intro ⟨enc, obs, hOk⟩
  have hNe : ∀ s₁ s₂ : DriveVaultsStage, s₁ ≠ s₂ → (enc s₁).val ≠ (enc s₂).val := by
    intro s₁ s₂ hne hEq
    have hO := congrArg obs (Fin.ext hEq)
    rw [hOk s₁, hOk s₂] at hO
    cases s₁ <;> cases s₂ <;> first | exact absurd rfl hne | exact absurd hO (by decide)
  have h12 := hNe .idle .searching (by decide)
  have h13 := hNe .idle .importing (by decide)
  have h23 := hNe .searching .importing (by decide)
  have b1 := (enc .idle).isLt
  have b2 := (enc .searching).isLt
  have b3 := (enc .importing).isLt
  omega

/-! ## Section 5: Pigeonhole Infrastructure & Independent Concurrent Guards Lower Bound (`≥ 2^n`) -/

/-- General finite pigeonhole principle: any injection `Fin m → Fin k` implies `m ≤ k`. -/
private theorem fin_injective_le {m k : Nat} (f : Fin m → Fin k)
    (hinj : ∀ a b, f a = f b → a = b) : m ≤ k := by
  induction m generalizing k with
  | zero => exact Nat.zero_le k
  | succ m ih =>
    cases k with
    | zero => exact Fin.elim0 (f ⟨0, Nat.zero_lt_succ m⟩)
    | succ k =>
      let last : Fin (m + 1) := ⟨m, Nat.lt_succ_self m⟩
      let p := (f last).val
      have hp : p < k + 1 := (f last).isLt
      -- Define g : Fin m → Fin k by skipping p
      let g : Fin m → Fin k := fun x =>
        let y := f ⟨x.val, Nat.lt_succ_of_lt x.isLt⟩
        if hlt : y.val < p then
          ⟨y.val, by omega⟩
        else
          have hne : y.val ≠ p := by
            intro heq
            have hFin : y = f last := Fin.ext heq
            have hArg := hinj ⟨x.val, Nat.lt_succ_of_lt x.isLt⟩ last hFin
            have hVal := congrArg Fin.val hArg
            dsimp only [last] at hVal
            omega
          ⟨y.val - 1, by have := y.isLt; omega⟩
      have hgInj : ∀ a b : Fin m, g a = g b → a = b := by
        intro a b hab
        have hVal := congrArg Fin.val hab
        dsimp only [g] at hVal
        let ya := f ⟨a.val, Nat.lt_succ_of_lt a.isLt⟩
        let yb := f ⟨b.val, Nat.lt_succ_of_lt b.isLt⟩
        have hyaNe : ya.val ≠ p := by
          intro heq
          have := congrArg Fin.val (hinj ⟨a.val, Nat.lt_succ_of_lt a.isLt⟩ last (Fin.ext heq))
          dsimp only [last] at this; omega
        have hybNe : yb.val ≠ p := by
          intro heq
          have := congrArg Fin.val (hinj ⟨b.val, Nat.lt_succ_of_lt b.isLt⟩ last (Fin.ext heq))
          dsimp only [last] at this; omega
        have hyEq : ya.val = yb.val := by
          change (if hlt : ya.val < p then (⟨ya.val, by omega⟩ : Fin k) else ⟨ya.val - 1, by have := ya.isLt; omega⟩).val =
            (if hlt : yb.val < p then (⟨yb.val, by omega⟩ : Fin k) else ⟨yb.val - 1, by have := yb.isLt; omega⟩).val at hVal
          by_cases haLt : ya.val < p <;> by_cases hbLt : yb.val < p <;> simp [haLt, hbLt] at hVal <;> omega
        have hArg := hinj ⟨a.val, Nat.lt_succ_of_lt a.isLt⟩ ⟨b.val, Nat.lt_succ_of_lt b.isLt⟩ (Fin.ext hyEq)
        have hValEq : a.val = b.val := congrArg (fun x : Fin (m + 1) => x.val) hArg
        exact Fin.ext hValEq
      exact Nat.succ_le_succ (ih g hgInj)

/-- Specification of `n` mutually independent concurrent operations (toggle bit `i` without
    blocking or disturbing any other bit `j ≠ i`). -/
def bitMaskOf (n : Nat) (mask : Fin (2 ^ n)) (i : Fin n) : Bool :=
  (mask.val / (2 ^ i.val)) % 2 == 1

private theorem bitMaskOf_injective (n : Nat) :
    ∀ a b : Fin (2 ^ n), (∀ i : Fin n, bitMaskOf n a i = bitMaskOf n b i) → a = b := by
  induction n with
  | zero =>
    intro a b _
    have ha : a.val < 1 := a.isLt
    have hb : b.val < 1 := b.isLt
    exact Fin.ext (by omega)
  | succ n ih =>
    intro a b hAll
    have h0 := hAll ⟨0, Nat.zero_lt_succ n⟩
    unfold bitMaskOf at h0
    simp only [Nat.pow_zero, Nat.div_one] at h0
    have hModEq : a.val % 2 = b.val % 2 := by
      have ha2 : a.val % 2 < 2 := Nat.mod_lt _ (by decide)
      have hb2 : b.val % 2 < 2 := Nat.mod_lt _ (by decide)
      cases ha : a.val % 2 <;> cases hb : b.val % 2 <;> simp [ha, hb] at h0 ⊢ <;> omega
    have haDiv : a.val / 2 < 2 ^ n := by
      have hPow : 2 ^ (n + 1) = 2 ^ n * 2 := Nat.pow_succ 2 n
      have hlt : a.val < 2 ^ (n + 1) := a.isLt
      omega
    have hbDiv : b.val / 2 < 2 ^ n := by
      have hPow : 2 ^ (n + 1) = 2 ^ n * 2 := Nat.pow_succ 2 n
      have hlt : b.val < 2 ^ (n + 1) := b.isLt
      omega
    have hDivAll : ∀ i : Fin n,
        bitMaskOf n ⟨a.val / 2, haDiv⟩ i = bitMaskOf n ⟨b.val / 2, hbDiv⟩ i := by
      intro i
      have hi := hAll ⟨i.val + 1, Nat.succ_lt_succ i.isLt⟩
      unfold bitMaskOf at hi ⊢
      have hDivPow : ∀ x k : Nat, x / 2 / 2 ^ k = x / 2 ^ (k + 1) := by
        intro x k
        rw [Nat.div_div_eq_div_mul, Nat.mul_comm, ← Nat.pow_succ]
      simpa [hDivPow] using hi
    have hDivEq := congrArg Fin.val (ih ⟨a.val / 2, haDiv⟩ ⟨b.val / 2, hbDiv⟩ hDivAll)
    dsimp only at hDivEq
    apply Fin.ext
    have := Nat.div_add_mod a.val 2
    have := Nat.div_add_mod b.val 2
    omega

/-- **Independent Concurrent Guards Exponential Lower Bound (`|S| ≥ 2^n`)**:
    Any finite state machine `Fin k` that can reach every subset of `n` independent concurrent
    guards and faithfully observe which guards are currently active MUST have `k ≥ 2^n` states.
    (Attempting to collapse `n` truly independent operations into fewer than `2^n` states—e.g.
    a single enum of size `n + 1`—is mathematically guaranteed to break concurrency!) -/
theorem independent_guards_exponential_lower_bound (n k : Nat)
    (reach : Fin (2 ^ n) → Fin k)
    (observe : Fin k → Fin n → Bool)
    (hFaithful : ∀ mask : Fin (2 ^ n), ∀ i : Fin n, observe (reach mask) i = bitMaskOf n mask i) :
    2 ^ n ≤ k := by
  apply fin_injective_le reach
  intro m₁ m₂ hEq
  apply bitMaskOf_injective n
  intro i
  rw [← hFaithful m₁ i, ← hFaithful m₂ i, hEq]

/-! ## Section 6: Global Anti-Bloat Optimality & Zero Dead-Branch Meta-Theorems -/

/-- A finite implementation `Fin S` against a specification with Myhill–Nerode minimal quotient
    `Fin M` is `FaithfulSpec` if every quotient class `q : Fin M` has a reachable realization
    `encode q : Fin S` preserving its canonical signature `decode (encode q) = q`. -/
def FaithfulSpec (M S : Nat) (encode : Fin M → Fin S) (decode : Fin S → Fin M) : Prop :=
  ∀ q : Fin M, decode (encode q) = q

/-- Number of redundant/ghost states (`StateSlack`) in an implementation of size `S` vs minimal `M`. -/
def StateSlack (M S : Nat) : Nat := S - M

/-- Exact zero-bloat condition: `decode` is bijective (every implementation state is reachable and
    no two distinct implementation states are observationally equivalent). -/
def ZeroStateSlack (M S : Nat) (encode : Fin M → Fin S) (decode : Fin S → Fin M) : Prop :=
  (∀ q : Fin M, decode (encode q) = q) ∧
  (∀ s : Fin S, encode (decode s) = s)

/-- **Global Anti-Bloat Unique Optimum Meta-Theorem**:
    For a specification with Myhill–Nerode minimal quotient size `M` and an implementation with
    state space size `S`:
    1. **Under-implementation (`S < M`)**: NO faithful implementation exists (guaranteed bug!).
    2. **Over-implementation / Bloat (`S > M`)**: Every faithful implementation has `StateSlack ≥ 1`
       and strictly contains a ghost/redundant state `s` (either unreachable or observationally
       duplicate of another state `s' ≠ s`).
    3. **Exact Global Optimum (`S = M`)**: A faithful implementation exists with `ZeroStateSlack`
       IF AND ONLY IF `S = M` (neither missing states nor redundant bloat!). -/
theorem anti_bloat_unique_global_optimum (M S : Nat) :
    -- (1) Under-implementation: S < M implies impossibility of faithful implementation
    (S < M → ¬ ∃ (enc : Fin M → Fin S) (dec : Fin S → Fin M), FaithfulSpec M S enc dec) ∧
    -- (2) Bloat: S > M implies slack ≥ 1 and existence of a duplicate/ghost state for any faithful impl
    (S > M →
      StateSlack M S ≥ 1 ∧
      ∀ (enc : Fin M → Fin S) (dec : Fin S → Fin M),
        FaithfulSpec M S enc dec →
        ∃ s : Fin S, enc (dec s) ≠ s) ∧
    -- (3) Exact global optimum: S = M iff there exists a faithful zero-slack implementation
    (S = M ↔ ∃ (enc : Fin M → Fin S) (dec : Fin S → Fin M), ZeroStateSlack M S enc dec) := by
  refine ⟨?_, ?_, ?_⟩
  · -- (1) S < M → no faithful implementation
    intro hLt ⟨enc, dec, hF⟩
    have hInj : ∀ a b : Fin M, enc a = enc b → a = b := by
      intro a b hEq
      have h1 := hF a
      have h2 := hF b
      rw [hEq] at h1
      exact h1.symm.trans h2
    have hLe := fin_injective_le enc hInj
    omega
  · -- (2) S > M → StateSlack ≥ 1 and ghost/redundant state exists
    intro hGt
    refine ⟨by unfold StateSlack; omega, ?_⟩
    intro enc dec _hF
    by_cases hAll : ∀ s : Fin S, enc (dec s) = s
    · exfalso
      have hDecInj : ∀ a b : Fin S, dec a = dec b → a = b := by
        intro a b hEq
        have ha := hAll a
        have hb := hAll b
        rw [hEq] at ha
        exact ha.symm.trans hb
      have hLe := fin_injective_le dec hDecInj
      omega
    · exact Classical.byContradiction fun hNo =>
        hAll fun s => Classical.byContradiction fun hNe => hNo ⟨s, hNe⟩
  · -- (3) S = M ↔ ∃ enc dec, ZeroStateSlack M S enc dec
    constructor
    · intro hEq
      subst hEq
      exact ⟨id, id, fun _ => rfl, fun _ => rfl⟩
    · intro ⟨enc, dec, hLeft, hRight⟩
      have hEncInj : ∀ a b : Fin M, enc a = enc b → a = b := by
        intro a b hEq
        have h1 := hLeft a
        have h2 := hLeft b
        rw [hEq] at h1
        exact h1.symm.trans h2
      have hDecInj : ∀ a b : Fin S, dec a = dec b → a = b := by
        intro a b hEq
        have h1 := hRight a
        have h2 := hRight b
        rw [hEq] at h1
        exact h1.symm.trans h2
      have h1 := fin_injective_le enc hEncInj
      have h2 := fin_injective_le dec hDecInj
      omega

/-- In `v1.1.9`, first launch opens the main window directly without auto-popping a blocking wizard.
    The startup prompt observation is constant (`false`), collapsing its Myhill–Nerode minimal
    quotient to cardinality `1` (`Fin 1`). -/
def directLaunchStartupObs (_legacyStage : Fin 3) : Bool := false

/-- **`SetupPromptStage` Deletion Theorem (`v1.1.9`)**:
    When startup unconditionally opens the main window without auto-prompting, the Myhill–Nerode
    quotient of startup prompt state has cardinality `1` (`ZeroStateSlack 1 1`), and retaining a
    3-state `SetupPromptStage` enum yields `StateSlack 1 3 = 2` redundant ghost states — proving
    `SetupPromptStage` is pure dead bloat and must be deleted. -/
theorem direct_launch_eliminates_setup_prompt_stage :
    (∀ s₁ s₂ : Fin 3, directLaunchStartupObs s₁ = directLaunchStartupObs s₂) ∧
    (∃ (enc : Fin 1 → Fin 1) (dec : Fin 1 → Fin 1),
        ZeroStateSlack 1 1 enc dec) ∧
    StateSlack 1 3 = 2 ∧
    (∀ (enc : Fin 1 → Fin 3) (dec : Fin 3 → Fin 1),
        FaithfulSpec 1 3 enc dec →
        ∃ s : Fin 3, enc (dec s) ≠ s) := by
  refine ⟨fun _ _ => rfl, ?_, rfl, ?_⟩
  · exact (anti_bloat_unique_global_optimum 1 1).2.2.mp rfl
  · exact ((anti_bloat_unique_global_optimum 1 3).2.1 (by omega)).2

/-- A branch `b : Fin B` of a decision table `(classify : Input → Fin B, table : Fin B → Out)` is
    essential (`BranchEssential`) if some reachable input `x` hits branch `b`. -/
def BranchEssential {Input : Type} {B : Nat} (classify : Input → Fin B) (b : Fin B) : Prop :=
  ∃ x : Input, classify x = b

/-- **Zero Dead-Branch Theorem (`essential_branches_zero_dead_code`)**:
    When every branch `b : Fin B` of a decision table is `BranchEssential`, modifying ANY single
    branch `b` to any distinct output `out' ≠ table b` changes the function's behavior on a
    concrete counterexample input `x` — proving zero dead/redundant branches exist! -/
theorem essential_branches_zero_dead_code {Input Out : Type} {B : Nat}
    (classify : Input → Fin B) (table : Fin B → Out)
    (hEss : ∀ b : Fin B, BranchEssential classify b) :
    ∀ (b : Fin B) (out' : Out), out' ≠ table b →
      let tableMut : Fin B → Out := fun k => if k = b then out' else table k
      ∃ x : Input, tableMut (classify x) ≠ table (classify x) := by
  intro b out' hNe
  obtain ⟨x, hx⟩ := hEss b
  refine ⟨x, ?_⟩
  simp [hx, hNe]

end AiFactory.Formal.UiStateQuotientAndAntiBloat
