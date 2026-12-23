/-!
# SyncReplayAndDecisionQuotient — Hierarchical `SyncState` Homomorphic Log Replay & `CloudSyncRules.Decide` 7-Quotient

Formally proves:

- **Part A (`SyncState.cs` — Hierarchical `List String` Paths, Split-Overlay Bugs & Homomorphic Op-Log)**:
  1. `buggy_unread_double_move_loses_baseline` — Constructive counterexample showing that the
     legacy split-overlay `MovePending` loses pending `v2` on a consecutive duplicate `Move(a, b)`.
  2. `buggy_overlay_tombstone_move_clobbers_destination` — Constructive counterexample showing
     that in the legacy split-overlay dictionary, `Remove(a) → Set(b, v_b) → Move(a, b)` moves
     the tombstone `pending[a] = some none` onto `b` and destroys `b`'s live `v_b`!
  3. `movePrefix_idempotent_disjoint` — On any disjoint paths (`¬ covers a b ∧ ¬ covers b a`,
     or `a = b`), consecutive `movePrefix a b` is strictly idempotent across all subtrees.
  4. `forgetPrefix_idempotent` — Consecutive `forgetPrefix p` is strictly idempotent.
  5. `homomorphic_unread_log_exact_equivalence` — General replay homomorphism theorem:
     for ANY initial `disk : DiskMap` and ANY arbitrary operation sequence `ops : List SyncOp`
     (any length, any combination of `setBaseline`, `removeBaseline`, `forgetPrefix`, `movePrefix`),
     replaying the compressed unread operation log recovers the EXACT same `DiskMap` as direct
     execution `runDirect disk ops` at EVERY path `p : SyncPath`!

- **Part B (`CloudSyncRules.cs` — `SyncDecision.Decide` 1:1 Model & 7-State Quotient)**:
  6. `decide_factors_through_7_quotient` — Exact 7-state response quotient factorization.
  7. `compare_content_resolves_in_one_step` — Single-step resolution of `.compareContent`.
  8. `unknown_always_pends` — `LocalKind.unknown` ALWAYS returns `.pending`.
  9. `divergent_edits_always_keep_both` — Divergent bound edits ALWAYS return `.keepBoth`.
-/

namespace AiFactory.Formal.SyncReplayAndDecisionQuotient

/-! ## Part A: Hierarchical `SyncPath`, Legacy Split-Overlay Bugs & Homomorphic Operation Log -/

/-- Hierarchical relative path segments matching `SyncState.Covers(prefix, key)` (`a/b/c` = `["a", "b", "c"]`). -/
abbrev SyncPath := List String
abbrev BaselineVal := Nat

/-- Disk baseline store: maps every hierarchical path to its optional baseline value. -/
abbrev DiskMap := SyncPath → Option BaselineVal

/-- Exact prefix containment matching C# `SyncState.Covers(prefix, key)`. -/
def covers (pre key : SyncPath) : Bool :=
  pre.isPrefixOf key

/-- Two paths are prefix-disjoint iff neither is a prefix of the other. -/
def disjointPaths (a b : SyncPath) : Bool :=
  !covers a b && !covers b a

/-! ### Prefix & Disjointness Lemmas -/

theorem covers_self (p : SyncPath) : covers p p = true := by
  unfold covers
  induction p with
  | nil => rfl
  | cons x xs ih => simp [List.isPrefixOf, ih]

theorem covers_append (pre suf : SyncPath) : covers pre (pre ++ suf) = true := by
  unfold covers
  induction pre with
  | nil => rfl
  | cons x xs ih => simp [ih]

private theorem covers_drop_append (pre p : SyncPath) (h : covers pre p = true) :
    pre ++ p.drop pre.length = p := by
  have hPre : pre <+: p := List.isPrefixOf_iff_prefix.mp h
  rcases hPre with ⟨t, rfl⟩
  simp

private theorem not_covers_append_of_disjoint {a b rel : SyncPath}
    (hDisj : covers a b = false ∧ covers b a = false) :
    covers b (a ++ rel) = false := by
  cases h : covers b (a ++ rel) with
  | false => rfl
  | true =>
    exfalso
    have hPre : b <+: a ++ rel := List.isPrefixOf_iff_prefix.mp h
    rcases hPre with ⟨t, ht⟩
    have hCases : (a <+: b) ∨ (b <+: a) := by
      rcases Nat.le_total a.length b.length with hle | hle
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
    rcases hCases with hab | hba
    · have := List.isPrefixOf_iff_prefix.mpr hab
      rw [show covers a b = a.isPrefixOf b from rfl, this] at hDisj
      exact Bool.noConfusion hDisj.1
    · have := List.isPrefixOf_iff_prefix.mpr hba
      rw [show covers b a = b.isPrefixOf a from rfl, this] at hDisj
      exact Bool.noConfusion hDisj.2

/-! ### Unified Direct & Homomorphic `SyncOp` Semantics -/

/-- Unified operation alphabet matching `SyncState.cs` (`SetBaseline`, `RemoveBaseline`,
    `ForgetBaselines`, `Move`). -/
inductive SyncOp where
  | setBaseline (path : SyncPath) (val : BaselineVal)
  | removeBaseline (path : SyncPath)
  | forgetPrefix (prefixPath : SyncPath)
  | movePrefix (fromPath toPath : SyncPath)
  deriving DecidableEq, Repr

/-- Exact 1:1 `MoveMatching(disk, fromPath, toPath)` semantics on hierarchical `SyncPath`:
    - If `fromPath == toPath`: no-op.
    - Otherwise, every present entry `fromPath ++ rel` moves to `toPath ++ rel` (overwriting
      any prior value at `toPath ++ rel`, while leaving `toPath ++ rel` intact if `disk (fromPath ++ rel) = none`!).
    - Every key covered by `fromPath` (not subsequently written by a moved descendant) is removed. -/
def movePrefixDirect (disk : DiskMap) (fromPath toPath : SyncPath) : DiskMap :=
  if fromPath == toPath then
    disk
  else
    fun p =>
      let afterRemove := if covers fromPath p then none else disk p
      if covers toPath p then
        let src := fromPath ++ p.drop toPath.length
        match disk src with
        | some v => some v
        | none   => afterRemove
      else
        afterRemove

/-- Exact 1:1 direct execution of a single `SyncOp` on `DiskMap`. -/
def applySyncOp (op : SyncOp) (disk : DiskMap) : DiskMap :=
  match op with
  | .setBaseline path val =>
      fun p => if p == path then some val else disk p
  | .removeBaseline path =>
      fun p => if p == path then none else disk p
  | .forgetPrefix pre =>
      fun p => if covers pre p then none else disk p
  | .movePrefix fromPath toPath =>
      movePrefixDirect disk fromPath toPath

/-- Direct execution of an arbitrary sequence `ops : List SyncOp` on `disk`. -/
def runDirect (disk : DiskMap) (ops : List SyncOp) : DiskMap :=
  ops.foldl (fun d op => applySyncOp op d) disk

/-! ### Legacy Split-Overlay Model (`_pendingBaselines` + `_pendingOps`) & Two Counterexamples -/

/-- Legacy pending overlay entry during `RecordRead.Unread`:
    - `none`         = untouched in overlay (inherit disk)
    - `some none`    = tombstone (`RemoveBaseline`)
    - `some (some v)`= pending value (`SetBaseline`). -/
abbrev PendingMap := SyncPath → Option (Option BaselineVal)

structure LegacySplitOverlay where
  pending : PendingMap
  ops     : List SyncOp

def emptyLegacyOverlay : LegacySplitOverlay :=
  { pending := fun _ => none, ops := [] }

/-- Legacy `MovePending` on split overlay: moves EVERY key in `pending` covered by `fromPath`
    (INCLUDING `some none` tombstones!) onto `toPath` and removes `toPath` entries first! -/
def movePendingLegacy (pm : PendingMap) (fromPath toPath : SyncPath) : PendingMap :=
  if fromPath == toPath then
    pm
  else
    fun p =>
      if covers toPath p then
        pm (fromPath ++ p.drop toPath.length)
      else if covers fromPath p then
        none
      else
        pm p

def stepLegacyOverlay (s : LegacySplitOverlay) (op : SyncOp) : LegacySplitOverlay :=
  match op with
  | .setBaseline path val =>
      { s with pending := fun p => if p == path then some (some val) else s.pending p }
  | .removeBaseline path =>
      { s with pending := fun p => if p == path then some none else s.pending p }
  | .forgetPrefix pre =>
      { pending := fun p => if covers pre p then none else s.pending p
        ops     := s.ops ++ [.forgetPrefix pre] }
  | .movePrefix fromPath toPath =>
      if fromPath == toPath then s
      else
        { pending := movePendingLegacy s.pending fromPath toPath
          ops     := s.ops ++ [.movePrefix fromPath toPath] }

def recoverLegacyOverlay (s : LegacySplitOverlay) (disk : DiskMap) : DiskMap :=
  let replayedDisk := runDirect disk s.ops
  fun p =>
    match s.pending p with
    | none      => replayedDisk p
    | some optV => optV

/-- **Counterexample 1 (`buggy_unread_double_move_loses_baseline`)**:
    `SetBaseline(["a.txt"], 20) → Move(["a.txt"], ["b.txt"]) → Move(["a.txt"], ["b.txt"])`
    under the legacy split-overlay drops pending `v2 = 20` at `["b.txt"]` and regresses to
    stale disk `some 10`, whereas direct execution (and the homomorphic op-log) preserves `some 20`! -/
theorem buggy_unread_double_move_loses_baseline :
    let a : SyncPath := ["a.txt"]
    let b : SyncPath := ["b.txt"]
    let disk : DiskMap := applySyncOp (.setBaseline a 10) (fun _ => none)
    let ops : List SyncOp := [.setBaseline a 20, .movePrefix a b, .movePrefix a b]
    let legacySt := ops.foldl stepLegacyOverlay emptyLegacyOverlay
    recoverLegacyOverlay legacySt disk b = some 10 ∧
    recoverLegacyOverlay legacySt disk b ≠ some 20 ∧
    runDirect disk ops b = some 20 := by
  decide

/-- **Counterexample 2 (`buggy_overlay_tombstone_move_clobbers_destination`)**:
    `Remove(["a.txt"]) → Set(["b.txt"], 99) → Move(["a.txt"], ["b.txt"])` on a disk initially
    having `a.txt = 10`: under the legacy split overlay, the tombstone `pending["a.txt"] = some none`
    moves onto `["b.txt"]` and CLOBBERS the live `v_b = 99` into `none`! Direct execution leaves
    `["b.txt"] = some 99` intact because `a.txt` was already absent when `Move` ran! -/
theorem buggy_overlay_tombstone_move_clobbers_destination :
    let a : SyncPath := ["a.txt"]
    let b : SyncPath := ["b.txt"]
    let disk : DiskMap := applySyncOp (.setBaseline a 10) (fun _ => none)
    let ops : List SyncOp := [.removeBaseline a, .setBaseline b 99, .movePrefix a b]
    let legacySt := ops.foldl stepLegacyOverlay emptyLegacyOverlay
    recoverLegacyOverlay legacySt disk b = none ∧
    runDirect disk ops b = some 99 := by
  decide

/-! ### Compressed Single Homomorphic Operation Log (`SyncState` Exact Replay) -/

/-- Exact idempotence of `forgetPrefix` for EVERY prefix `pre` and EVERY `disk`. -/
theorem forgetPrefix_idempotent (pre : SyncPath) (disk : DiskMap) :
    ∀ p : SyncPath,
      applySyncOp (.forgetPrefix pre) (applySyncOp (.forgetPrefix pre) disk) p =
      applySyncOp (.forgetPrefix pre) disk p := by
  intro p
  unfold applySyncOp
  cases h : covers pre p <;> simp [h]

/-- Exact idempotence of `movePrefix a b` whenever `a = b` or `disjointPaths a b = true`
    (`¬ covers a b ∧ ¬ covers b a`). -/
theorem movePrefix_idempotent_disjoint (a b : SyncPath) (disk : DiskMap)
    (hSafe : a = b ∨ (covers a b = false ∧ covers b a = false)) :
    ∀ p : SyncPath,
      applySyncOp (.movePrefix a b) (applySyncOp (.movePrefix a b) disk) p =
      applySyncOp (.movePrefix a b) disk p := by
  intro p
  rcases hSafe with rfl | hDisj
  · simp [applySyncOp, movePrefixDirect]
  · have hNe : a ≠ b := by
      intro hEq; subst hEq
      have := covers_self a
      rw [this] at hDisj
      exact Bool.noConfusion hDisj.1
    have hBeq : (a == b) = false := beq_false_of_ne hNe
    unfold applySyncOp movePrefixDirect
    simp only [hBeq, Bool.false_eq_true, ↓reduceIte]
    have hClearedAfterFirst : ∀ rel : SyncPath,
        (if covers b (a ++ rel) then
          match disk (a ++ (a ++ rel).drop b.length) with
          | some v => some v
          | none => if covers a (a ++ rel) then none else disk (a ++ rel)
        else if covers a (a ++ rel) then none else disk (a ++ rel)) = none := by
      intro rel
      have hNotCovB : covers b (a ++ rel) = false := not_covers_append_of_disjoint hDisj
      have hCovA : covers a (a ++ rel) = true := covers_append a rel
      simp [hNotCovB, hCovA]
    by_cases hCovB : covers b p = true
    · simp only [hCovB, ↓reduceIte, hClearedAfterFirst]
      have hNotCovA : covers a p = false := by
        have hpEq : b ++ p.drop b.length = p := covers_drop_append b p hCovB
        rw [← hpEq]
        exact not_covers_append_of_disjoint ⟨hDisj.2, hDisj.1⟩
      simp [hNotCovA]
    · have hCovBF : covers b p = false := by
        cases h : covers b p with
        | false => rfl
        | true => exact absurd h hCovB
      simp only [hCovBF, Bool.false_eq_true, ↓reduceIte]
      by_cases hCovA : covers a p = true
      · simp [hCovA]
      · have hCovAF : covers a p = false := by
          cases h : covers a p with
          | false => rfl
          | true => exact absurd h hCovA
        simp [hCovAF]

/-- Append one `SyncOp` to the compressed unread operation log, deduplicating consecutive
    idempotent `forgetPrefix p`, consecutive safe `movePrefix a b` (`a = b` or disjoint),
    and no-op `movePrefix a a`. -/
def appendCompressedOp (log : List SyncOp) (op : SyncOp) : List SyncOp :=
  match op with
  | .movePrefix a b =>
      if a == b then
        log
      else if log.getLast? == some (.movePrefix a b) && disjointPaths a b then
        log
      else
        log ++ [op]
  | .forgetPrefix pre =>
      if log.getLast? == some (.forgetPrefix pre) then
        log
      else
        log ++ [op]
  | _ =>
      log ++ [op]

def recordUnreadOps (log : List SyncOp) (ops : List SyncOp) : List SyncOp :=
  ops.foldl appendCompressedOp log

/-- Recover by replaying the single homomorphic compressed operation log onto `disk`. -/
def recoverUnreadLog (log : List SyncOp) (disk : DiskMap) : DiskMap :=
  runDirect disk log

private theorem runDirect_append (disk : DiskMap) (xs ys : List SyncOp) :
    runDirect disk (xs ++ ys) = runDirect (runDirect disk xs) ys := by
  simp [runDirect, List.foldl_append]

private theorem getLast?_eq_some_iff_append {α : Type} (xs : List α) (x : α) :
    xs.getLast? = some x → ∃ init : List α, xs = init ++ [x] := by
  induction xs with
  | nil => intro h; simp at h
  | cons a rest ih =>
    cases rest with
    | nil =>
      intro h
      simp only [List.getLast?_singleton, Option.some.injEq] at h
      subst h
      exact ⟨[], rfl⟩
    | cons b bs =>
      intro h
      have hLast : (b :: bs).getLast? = some x := by simpa [List.getLast?] using h
      obtain ⟨init, hInit⟩ := ih hLast
      exact ⟨a :: init, by simp [hInit]⟩

private theorem appendCompressedOp_exact (log : List SyncOp) (op : SyncOp) (disk : DiskMap) :
    ∀ p : SyncPath,
      recoverUnreadLog (appendCompressedOp log op) disk p =
      applySyncOp op (recoverUnreadLog log disk) p := by
  intro p
  cases op with
  | setBaseline path val =>
    simp [appendCompressedOp, recoverUnreadLog, runDirect]
  | removeBaseline path =>
    simp [appendCompressedOp, recoverUnreadLog, runDirect]
  | forgetPrefix pre =>
    unfold appendCompressedOp
    by_cases hDup : (log.getLast? == some (.forgetPrefix pre)) = true
    · simp only [hDup, ↓reduceIte]
      have hLast : log.getLast? = some (.forgetPrefix pre) := eq_of_beq hDup
      obtain ⟨init, hInit⟩ := getLast?_eq_some_iff_append log (.forgetPrefix pre) hLast
      rw [hInit]
      simp only [recoverUnreadLog]
      rw [runDirect_append]
      simp only [runDirect, List.foldl_cons, List.foldl_nil]
      exact (forgetPrefix_idempotent pre (runDirect disk init) p).symm
    · have hDupF : (log.getLast? == some (.forgetPrefix pre)) = false := by
        cases h : (log.getLast? == some (.forgetPrefix pre)) with
        | false => rfl
        | true => exact absurd h hDup
      simp [hDupF, recoverUnreadLog, runDirect]
  | movePrefix a b =>
    unfold appendCompressedOp
    by_cases hEq : (a == b) = true
    · simp only [hEq, ↓reduceIte]
      simp [applySyncOp, movePrefixDirect, hEq]
    · have hEqF : (a == b) = false := by
        cases h : (a == b) with
        | false => rfl
        | true => exact absurd h hEq
      simp only [hEqF, Bool.false_eq_true, ↓reduceIte]
      by_cases hDup : (log.getLast? == some (.movePrefix a b) && disjointPaths a b) = true
      · simp only [hDup, ↓reduceIte]
        simp only [Bool.and_eq_true, beq_iff_eq] at hDup
        obtain ⟨hLast, hDisjBool⟩ := hDup
        obtain ⟨init, hInit⟩ := getLast?_eq_some_iff_append log (.movePrefix a b) hLast
        unfold disjointPaths at hDisjBool
        simp only [Bool.and_eq_true, Bool.not_eq_true'] at hDisjBool
        rw [hInit]
        simp only [recoverUnreadLog]
        rw [runDirect_append]
        simp only [runDirect, List.foldl_cons, List.foldl_nil]
        exact (movePrefix_idempotent_disjoint a b (runDirect disk init) (Or.inr hDisjBool) p).symm
      · have hDupF : (log.getLast? == some (.movePrefix a b) && disjointPaths a b) = false := by
          cases h : (log.getLast? == some (.movePrefix a b) && disjointPaths a b) with
          | false => rfl
          | true => exact absurd h hDup
        simp [hDupF, recoverUnreadLog, runDirect]

/-- **General Unread Replay Exact Homomorphism Theorem (`homomorphic_unread_log_exact_equivalence`)**:
    For ANY initial `disk : DiskMap` and ANY arbitrary operation sequence `ops : List SyncOp`
    (arbitrary length and any combination of `setBaseline`, `removeBaseline`, `forgetPrefix`,
    `movePrefix`), replaying the compressed unread operation log produces the EXACT same
    baseline map as direct execution `runDirect disk ops` at EVERY hierarchical path `p`! -/
theorem homomorphic_unread_log_exact_equivalence (disk : DiskMap) (ops : List SyncOp) :
    ∀ p : SyncPath,
      recoverUnreadLog (recordUnreadOps [] ops) disk p = runDirect disk ops p := by
  have hGen : ∀ (os : List SyncOp) (log : List SyncOp) (d : DiskMap),
      (∀ q, recoverUnreadLog log disk q = d q) →
      ∀ q, recoverUnreadLog (recordUnreadOps log os) disk q = runDirect d os q := by
    intro os
    induction os with
    | nil =>
      intro log d hEq q
      exact hEq q
    | cons op rest ih =>
      intro log d hEq q
      have hFunEq : recoverUnreadLog log disk = d := funext hEq
      have hStep : ∀ r, recoverUnreadLog (appendCompressedOp log op) disk r = applySyncOp op d r := by
        intro r
        rw [appendCompressedOp_exact log op disk r, hFunEq]
      exact ih (appendCompressedOp log op) (applySyncOp op d) hStep q
  exact hGen ops [] disk (fun _ => rfl)

/-! ### Computable Association-List Evaluator for Differential Golden Vectors (`#eval`) -/

/-- Exact computable execution of `ops : List SyncOp` on a finite list of `(SyncPath, BaselineVal)` entries,
    returning sorted `(path, val)` pairs for direct differential testing against C# `SyncState`. -/
def runSyncOpsList (initial : List (SyncPath × BaselineVal)) (ops : List SyncOp) :
    List (SyncPath × BaselineVal) :=
  let disk0 : DiskMap := fun p => (initial.find? (fun kv => kv.1 == p)).map Prod.snd
  let finalDisk := recoverUnreadLog (recordUnreadOps [] ops) disk0
  -- Collect all candidate paths that could exist (initial paths, op paths, and moved paths)
  let stepCandidates (cands : List SyncPath) (op : SyncOp) : List SyncPath :=
    match op with
    | .setBaseline p _ => if cands.contains p then cands else cands ++ [p]
    | .removeBaseline _ => cands
    | .forgetPrefix _ => cands
    | .movePrefix a b =>
        let moved := cands.filterMap fun p =>
          if covers a p then some (b ++ p.drop a.length) else none
        moved.foldl (fun acc m => if acc.contains m then acc else acc ++ [m]) cands
  let initCands := initial.map Prod.fst
  let allCands := ops.foldl stepCandidates initCands
  allCands.filterMap fun p => (finalDisk p).map (fun v => (p, v))

/-! ## Part B: `CloudSyncRules.Decide` 1:1 Model & 7-State Response Quotient -/

/-- Exact 6-way action enum from `CloudSyncRules.cs` (`SyncAction`). -/
inductive SyncAction where
  | nothing
  | takeVault
  | sendLocal
  | keepBoth
  | pending
  | compareContent
  deriving DecidableEq, Repr

/-- Exact 4-way local evidence kind from `CloudSyncRules.cs` (`LocalKind`). -/
inductive LocalKind where
  | noData
  | inSync
  | content
  | unknown
  deriving DecidableEq, Repr

abbrev ObjId := Nat
abbrev RevId := Nat
abbrev HashVal := Nat
abbrev FileIdVal := Nat

/-- Model of `SyncBaseline` (`IsBound` is explicit). -/
structure SyncBaseline where
  isBound        : Bool
  remoteId       : ObjId
  remoteRevision : RevId
  plainSha256    : Option HashVal
  localFileId    : Option FileIdVal
  deriving DecidableEq, Repr

structure LocalEvidence where
  kind   : LocalKind
  sha256 : Option HashVal
  fileId : Option FileIdVal
  deriving DecidableEq, Repr

structure RemoteEvidence where
  revision : Option RevId
  sha256   : Option HashVal
  objectId : Option ObjId
  deriving DecidableEq, Repr

/-- Boolean evidence summary extracted from `(ancestor, localEv, remote)`. -/
structure SyncDecisionFlags where
  kind            : LocalKind
  hasBoundAnc     : Bool
  sameFile        : Bool
  remoteUnchanged : Bool
  localMatchesAnc : Bool
  hasRemoteSha    : Bool
  remoteEqLocal   : Bool
  deriving DecidableEq, Repr

def extractFlags (ancestor : Option SyncBaseline) (localEv : LocalEvidence)
    (remote : RemoteEvidence) : SyncDecisionFlags :=
  let boundAnc : Option SyncBaseline :=
    match ancestor with
    | some a => if a.isBound then some a else none
    | none   => none
  let hasBound := boundAnc.isSome
  let sameFile :=
    match boundAnc with
    | none     => false
    | some anc => anc.localFileId.isNone || localEv.fileId.isNone || (anc.localFileId == localEv.fileId)
  let remoteUnchanged :=
    match boundAnc, remote.objectId, remote.revision with
    | some anc, some oid, some rev => (oid == anc.remoteId) && (rev == anc.remoteRevision)
    | _,        _,        _        => false
  let localMatchesAnc :=
    match boundAnc with
    | none     => false
    | some anc => anc.plainSha256.isSome && (localEv.sha256 == anc.plainSha256)
  let hasRemoteSha := remote.sha256.isSome
  let remoteEqLocal :=
    match remote.sha256 with
    | none      => false
    | some rSha => some rSha == localEv.sha256
  { kind            := localEv.kind
    hasBoundAnc     := hasBound
    sameFile        := sameFile
    remoteUnchanged := remoteUnchanged
    localMatchesAnc := localMatchesAnc
    hasRemoteSha    := hasRemoteSha
    remoteEqLocal   := remoteEqLocal }

/-- Exact 1:1 decision table of `CloudSyncRules.SyncDecision.Decide` on extracted flags. -/
def decideOnFlags (f : SyncDecisionFlags) : SyncAction :=
  if f.kind == .unknown then
    .pending
  else if !f.hasBoundAnc then
    match f.kind with
    | .noData  => .takeVault
    | .inSync  => .pending
    | .unknown => .pending
    | .content =>
        if !f.hasRemoteSha then .compareContent
        else if f.remoteEqLocal then .nothing
        else .pending
  else if f.remoteUnchanged then
    match f.kind with
    | .noData  => if !f.sameFile then .takeVault else .nothing
    | .inSync  => if !f.sameFile then .pending else .nothing
    | .unknown => .pending
    | .content => if f.localMatchesAnc then .nothing else .sendLocal
  else
    match f.kind with
    | .noData  => if f.sameFile then .takeVault else .pending
    | .inSync  => if f.sameFile then .takeVault else .pending
    | .unknown => .pending
    | .content =>
        if f.hasRemoteSha && f.remoteEqLocal then .nothing
        else if f.localMatchesAnc then .takeVault
        else if !f.hasRemoteSha then .compareContent
        else .keepBoth

/-- Exact 1:1 model of `CloudSyncRules.SyncDecision.Decide(ancestor, local, remote)`. -/
def decideSync (ancestor : Option SyncBaseline) (localEv : LocalEvidence) (remote : RemoteEvidence) :
    SyncAction :=
  decideOnFlags (extractFlags ancestor localEv remote)

/-- Exact 7-state quotient capturing every behavioral equivalence class of `decideSync`. -/
inductive DecisionQuotient where
  | qNothing
  | qTakeVault
  | qSendLocal
  | qKeepBoth
  | qPending
  | qCompareUnbound
  | qCompareDivergent
  deriving DecidableEq, Repr

def toQuotientFlags (f : SyncDecisionFlags) : DecisionQuotient :=
  if f.kind == .unknown then
    .qPending
  else if !f.hasBoundAnc then
    match f.kind with
    | .noData  => .qTakeVault
    | .inSync  => .qPending
    | .unknown => .qPending
    | .content =>
        if !f.hasRemoteSha then .qCompareUnbound
        else if f.remoteEqLocal then .qNothing
        else .qPending
  else if f.remoteUnchanged then
    match f.kind with
    | .noData  => if !f.sameFile then .qTakeVault else .qNothing
    | .inSync  => if !f.sameFile then .qPending else .qNothing
    | .unknown => .qPending
    | .content => if f.localMatchesAnc then .qNothing else .qSendLocal
  else
    match f.kind with
    | .noData  => if f.sameFile then .qTakeVault else .qPending
    | .inSync  => if f.sameFile then .qTakeVault else .qPending
    | .unknown => .qPending
    | .content =>
        if f.hasRemoteSha && f.remoteEqLocal then .qNothing
        else if f.localMatchesAnc then .qTakeVault
        else if !f.hasRemoteSha then .qCompareDivergent
        else .qKeepBoth

def toQuotient (ancestor : Option SyncBaseline) (localEv : LocalEvidence) (remote : RemoteEvidence) :
    DecisionQuotient :=
  toQuotientFlags (extractFlags ancestor localEv remote)

def quotientAction : DecisionQuotient → SyncAction
  | .qNothing          => .nothing
  | .qTakeVault        => .takeVault
  | .qSendLocal        => .sendLocal
  | .qKeepBoth         => .keepBoth
  | .qPending          => .pending
  | .qCompareUnbound   => .compareContent
  | .qCompareDivergent => .compareContent

def quotientResolveHash (q : DecisionQuotient) (hashesEqual : Bool) : SyncAction :=
  match q with
  | .qCompareUnbound   => if hashesEqual then .nothing else .pending
  | .qCompareDivergent => if hashesEqual then .nothing else .keepBoth
  | other              => quotientAction other

/-! ### Theorem 6: Exact 7-Quotient Factorization -/

private theorem decideOnFlags_factors (f : SyncDecisionFlags) :
    decideOnFlags f = quotientAction (toQuotientFlags f) := by
  rcases f with ⟨k, hb, sf, ru, la, hr, re⟩
  cases k <;> cases hb <;> cases sf <;> cases ru <;> cases la <;> cases hr <;> cases re <;> rfl

theorem decide_factors_through_7_quotient
    (ancestor : Option SyncBaseline) (localEv : LocalEvidence) (remote : RemoteEvidence) :
    decideSync ancestor localEv remote = quotientAction (toQuotient ancestor localEv remote) :=
  decideOnFlags_factors (extractFlags ancestor localEv remote)

/-! ### Theorem 7: `CompareContent` Always Resolves in One Step -/

private theorem compare_on_flags_resolves (f : SyncDecisionFlags) (eqHash : Bool)
    (hCmp : decideOnFlags f = .compareContent) :
    let f' := { f with hasRemoteSha := true, remoteEqLocal := eqHash }
    decideOnFlags f' ≠ .compareContent ∧
    decideOnFlags f' = quotientResolveHash (toQuotientFlags f) eqHash := by
  rcases f with ⟨k, hb, sf, ru, la, hr, re⟩
  cases k <;> cases hb <;> cases sf <;> cases ru <;> cases la <;> cases hr <;> cases re <;> cases eqHash <;>
    simp [decideOnFlags, toQuotientFlags, quotientResolveHash] at hCmp ⊢

theorem compare_content_resolves_in_one_step
    (ancestor : Option SyncBaseline) (localEv : LocalEvidence) (remote : RemoteEvidence)
    (rSha : HashVal)
    (hCmp : decideSync ancestor localEv remote = .compareContent) :
    let next := decideSync ancestor localEv { remote with sha256 := some rSha }
    next ≠ .compareContent ∧
    next = quotientResolveHash (toQuotient ancestor localEv remote) (some rSha == localEv.sha256) := by
  have hFlagsEq : extractFlags ancestor localEv { remote with sha256 := some rSha } =
      { extractFlags ancestor localEv remote with
        hasRemoteSha := true
        remoteEqLocal := (some rSha == localEv.sha256) } := by
    unfold extractFlags
    rfl
  dsimp only [decideSync, toQuotient] at hCmp ⊢
  rw [hFlagsEq]
  exact compare_on_flags_resolves (extractFlags ancestor localEv remote) (some rSha == localEv.sha256) hCmp

/-! ### Theorem 8: `LocalKind.unknown` Never Overwrites or Deletes -/

theorem unknown_always_pends
    (ancestor : Option SyncBaseline) (localEv : LocalEvidence) (remote : RemoteEvidence)
    (hUnk : localEv.kind = .unknown) :
    decideSync ancestor localEv remote = .pending := by
  simp [decideSync, decideOnFlags, extractFlags, hUnk]

/-! ### Theorem 9: Divergent Edits Always Keep Both -/

theorem divergent_edits_always_keep_both
    (anc : SyncBaseline) (localEv : LocalEvidence) (remote : RemoteEvidence)
    (lSha rSha : HashVal)
    (hBound : anc.isBound = true)
    (hLocalKind : localEv.kind = .content)
    (hLocalSha : localEv.sha256 = some lSha)
    (hRemoteSha : remote.sha256 = some rSha)
    (hRemoteChanged :
      ¬ (remote.objectId = some anc.remoteId ∧ remote.revision = some anc.remoteRevision))
    (hLocalChanged : anc.plainSha256 ≠ some lSha)
    (hDiffContent : rSha ≠ lSha) :
    decideSync (some anc) localEv remote = .keepBoth := by
  have hRU : (match some anc, remote.objectId, remote.revision with
      | some a, some oid, some rev => (oid == a.remoteId) && (rev == a.remoteRevision)
      | _,      _,        _        => false) = false := by
    cases ho : remote.objectId with
    | none => rfl
    | some oid =>
      cases hr : remote.revision with
      | none => rfl
      | some rev =>
        simp only [Bool.and_eq_false_iff, beq_eq_false_iff_ne]
        by_cases h1 : oid = anc.remoteId
        · right
          intro h2
          exact hRemoteChanged ⟨by rw [ho, h1], by rw [hr, h2]⟩
        · left; exact h1
  have hDiffBeq : (some rSha == some lSha) = false := by
    simp [hDiffContent]
  have hAncDiff : (some lSha == anc.plainSha256) = false := by
    exact beq_false_of_ne (fun h => hLocalChanged h.symm)
  simp [decideSync, decideOnFlags, extractFlags, hBound, hLocalKind, hLocalSha, hRemoteSha, hRU, hDiffBeq, hAncDiff]

end AiFactory.Formal.SyncReplayAndDecisionQuotient
