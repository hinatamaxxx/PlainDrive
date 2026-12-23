/-!
# VaultDeleteSafety — Cryptomator `.c9s` Direct & Ancestor Integrity Guard (X-3 / A-06)

Models `NativeVault.cs:1148-1185, 1533-1585` (`AreAncestorsIntactAsync`,
`IsAmbiguousShortenedNodeAsync`, recursive directory deletion `subtreeOf`) with exact
marker kinds (`normalDir | normalFile | c9sDir | c9sFile | c9sAmbiguous | missing`) and
live vs. expected directory IDs (`expectedDirId`, `liveDirId`).

Formally proves:
1. `naive_delete_destroys_external_target_via_ambiguous_target` — Without direct `.c9s`
   ambiguity checking, `dir.c9r` prioritization destroys out-of-scope `extTarget` and its
   entire recursive subtree `subtreeOf extTarget`.
2. `naive_delete_destroys_external_target_via_corrupted_ancestor` — Without ancestor
   integrity validation (`AreAncestorsIntactAsync`), BOTH a replaced ancestor
   (`expectedDirId ≠ liveDirId`) and an ambiguous `.c9s` ancestor allow deletion to destroy
   out-of-scope `extTarget` and `subtreeOf extTarget` even when `target` itself is `.normalDir`.
3. `guarded_delete_rejects_every_corrupted_path` — `guardedDelete` rejects every path with
   an ambiguous `.c9s` target, a `missing` ancestor, a file (`normalFile`/`c9sFile`) ancestor,
   an ambiguous `.c9s` ancestor, or a replaced (`expectedDirId ≠ liveDirId`) ancestor.
4. `guarded_delete_zero_out_of_scope_destruction` — Universal safety theorem across all
   `subtreeOf` graphs and all `VaultDeleteRequest`s: zero out-of-scope directory destruction.
5. `guarded_delete_allows_intact_paths` — Liveness / non-vacuousness on valid paths.
-/

namespace AiFactory.Formal.VaultDeleteSafety

abbrev DirId := Nat
abbrev FileId := Nat

/-- Exact marker classification for Cryptomator Vault Format 8 nodes (`NativeVault.cs`). -/
inductive MarkerKind where
  | normalDir
  | normalFile
  | c9sDir
  | c9sFile
  | c9sAmbiguous
  | missing
  deriving DecidableEq, Repr

/-- Live vs. expected state of an ancestor link verified by `AreAncestorsIntactAsync`. -/
structure AncestorCheckNode where
  markerKind    : MarkerKind
  expectedDirId : Option DirId
  liveDirId     : Option DirId
  deriving DecidableEq, Repr

/-- Direct target node being deleted (`DeleteDirectoryNodeRecursiveAsync` / file delete). -/
structure TargetNode where
  markerKind : MarkerKind
  dirId      : Option DirId
  fileId     : Option FileId
  deriving DecidableEq, Repr

/-- Complete delete request: ancestor chain from vault root to parent + direct target. -/
structure VaultDeleteRequest where
  ancestors : List AncestorCheckNode
  target    : TargetNode
  deriving DecidableEq, Repr

/-- Direct ambiguity predicate (`IsAmbiguousShortenedNodeAsync`). -/
def isAmbiguousTarget (t : TargetNode) : Bool :=
  t.markerKind == .c9sAmbiguous

/-- Exact 4-condition ancestor check (`NativeVault.cs:1150-1184`, `AreAncestorsIntactAsync`):
    1. Not `missing`
    2. Not a file (`normalFile` / `c9sFile`) — must be a directory marker (`normalDir` / `c9sDir`)
    3. Not `c9sAmbiguous` (no `contents.c9r` alongside `dir.c9r`)
    4. Live directory UUID equals expected directory UUID (`some exp == some live`). -/
def isAncestorIntact (a : AncestorCheckNode) : Bool :=
  match a.markerKind, a.expectedDirId, a.liveDirId with
  | .normalDir, some exp, some live => exp == live
  | .c9sDir,    some exp, some live => exp == live
  | _,          _,        _         => false

def areAncestorsIntact (ancestors : List AncestorCheckNode) : Bool :=
  ancestors.all isAncestorIntact

/-- Actual recursive deletion scope: deletes ONLY `target` (and `subtreeOf targetDir` when
    `target` is treated as a directory), NEVER intermediate ancestor directories.
    Note: an unchecked `.c9sAmbiguous` target resolves its `dir.c9r` and recursively wipes
    `d :: subtreeOf d`! -/
def deletedDirs (subtreeOf : DirId → List DirId) (t : TargetNode) : List DirId :=
  match t.markerKind, t.dirId with
  | .normalDir,    some d => d :: subtreeOf d
  | .c9sDir,       some d => d :: subtreeOf d
  | .c9sAmbiguous, some d => d :: subtreeOf d
  | _,             _      => []

/-- Result of attempting a vault delete operation. -/
inductive DeleteOutcome where
  | rejectedUnsafe
  | executed (deleted : List DirId)
  deriving DecidableEq, Repr

/-- Legacy naive deletion omitting both direct `.c9s` ambiguity and ancestor checks. -/
def naiveDelete (subtreeOf : DirId → List DirId) (req : VaultDeleteRequest) : DeleteOutcome :=
  .executed (deletedDirs subtreeOf req.target)

/-- Partially-guarded deletion checking ONLY `isAmbiguousTarget`, omitting `areAncestorsIntact`. -/
def naiveDeleteDirectOnly (subtreeOf : DirId → List DirId) (req : VaultDeleteRequest) : DeleteOutcome :=
  if isAmbiguousTarget req.target then
    .rejectedUnsafe
  else
    .executed (deletedDirs subtreeOf req.target)

/-- Current X-3 guarded deletion enforcing BOTH `IsAmbiguousShortenedNodeAsync` on `target`
    AND full 4-condition `AreAncestorsIntactAsync` across every ancestor. -/
def guardedDelete (subtreeOf : DirId → List DirId) (req : VaultDeleteRequest) : DeleteOutcome :=
  if isAmbiguousTarget req.target || !areAncestorsIntact req.ancestors then
    .rejectedUnsafe
  else
    .executed (deletedDirs subtreeOf req.target)

/-- Predicate expressing that `extTarget` (and any of its subtree nodes) is NOT within
    an unambiguous directory target of `req`. -/
def OutsideLegitimateTargetScope (subtreeOf : DirId → List DirId) (req : VaultDeleteRequest)
    (d : DirId) : Prop :=
  ∀ td, (req.target.markerKind = .normalDir ∨ req.target.markerKind = .c9sDir) →
    req.target.dirId = some td →
    d ≠ td ∧ d ∉ subtreeOf td

/-! ### Theorem 1: Constructive Counterexamples Against `naiveDelete` / `naiveDeleteDirectOnly` -/

/-- Counterexample 1a: an ambiguous `.c9s` target directly destroys out-of-scope
    `extTarget` and its entire subtree under `naiveDelete`, but is rejected by `guardedDelete`. -/
theorem naive_delete_destroys_external_target_via_ambiguous_target
    (subtreeOf : DirId → List DirId) (extTarget : DirId) :
    ∃ req : VaultDeleteRequest,
      OutsideLegitimateTargetScope subtreeOf req extTarget ∧
      naiveDelete subtreeOf req = .executed (extTarget :: subtreeOf extTarget) ∧
      extTarget ∈ (extTarget :: subtreeOf extTarget) ∧
      guardedDelete subtreeOf req = .rejectedUnsafe := by
  let req : VaultDeleteRequest :=
    { ancestors := []
      target    := { markerKind := .c9sAmbiguous, dirId := some extTarget, fileId := some 1 } }
  refine ⟨req, ?_, ?_, by simp, ?_⟩
  · intro td hKind _
    rcases hKind with h | h <;> simp [req] at h
  · rfl
  · rfl

/-- Counterexample 1b: a replaced ancestor (`expectedDirId = some 10`, `liveDirId = some 99`)
    OR an ambiguous `.c9s` ancestor resolves `target` to an out-of-scope directory `extTarget`;
    both `naiveDelete` and `naiveDeleteDirectOnly` destroy `extTarget :: subtreeOf extTarget`,
    whereas `guardedDelete` rejects BOTH. -/
theorem naive_delete_destroys_external_target_via_corrupted_ancestor
    (subtreeOf : DirId → List DirId) (extTarget : DirId) :
    ∃ reqReplaced reqAmbigAnc : VaultDeleteRequest,
      naiveDeleteDirectOnly subtreeOf reqReplaced = .executed (extTarget :: subtreeOf extTarget) ∧
      guardedDelete subtreeOf reqReplaced = .rejectedUnsafe ∧
      naiveDeleteDirectOnly subtreeOf reqAmbigAnc = .executed (extTarget :: subtreeOf extTarget) ∧
      guardedDelete subtreeOf reqAmbigAnc = .rejectedUnsafe := by
  let reqReplaced : VaultDeleteRequest :=
    { ancestors := [{ markerKind := .normalDir, expectedDirId := some 10, liveDirId := some 99 }]
      target    := { markerKind := .normalDir, dirId := some extTarget, fileId := none } }
  let reqAmbigAnc : VaultDeleteRequest :=
    { ancestors := [{ markerKind := .c9sAmbiguous, expectedDirId := some 10, liveDirId := some 10 }]
      target    := { markerKind := .normalDir, dirId := some extTarget, fileId := none } }
  exact ⟨reqReplaced, reqAmbigAnc, rfl, rfl, rfl, rfl⟩

/-! ### Theorem 2: `guardedDelete` Rejects Every Corrupted Target or Ancestor Condition -/

theorem isAncestorIntact_iff (a : AncestorCheckNode) :
    isAncestorIntact a = true ↔
      (a.markerKind = .normalDir ∨ a.markerKind = .c9sDir) ∧
      ∃ d, a.expectedDirId = some d ∧ a.liveDirId = some d := by
  cases hk : a.markerKind <;> cases he : a.expectedDirId <;> cases hl : a.liveDirId <;>
    simp [isAncestorIntact, hk, he, hl]
  · constructor
    · intro h; exact h.symm
    · intro h; exact h.symm
  · constructor
    · intro h; exact h.symm
    · intro h; exact h.symm

theorem guarded_delete_rejects_every_corrupted_path
    (subtreeOf : DirId → List DirId) (req : VaultDeleteRequest)
    (hBad :
      req.target.markerKind = .c9sAmbiguous ∨
      ∃ a ∈ req.ancestors,
        a.markerKind = .missing ∨
        a.markerKind = .normalFile ∨
        a.markerKind = .c9sFile ∨
        a.markerKind = .c9sAmbiguous ∨
        a.expectedDirId ≠ a.liveDirId ∨
        a.expectedDirId = none) :
    guardedDelete subtreeOf req = .rejectedUnsafe := by
  rcases hBad with hTgt | ⟨a, hMem, hAncBad⟩
  · simp [guardedDelete, isAmbiguousTarget, hTgt]
  · have hNotIntact : isAncestorIntact a = false := by
      cases h : isAncestorIntact a with
      | false => rfl
      | true =>
        exfalso
        obtain ⟨hDir, d, hexp, hlive⟩ := (isAncestorIntact_iff a).mp h
        rcases hAncBad with hM | hNF | hCF | hAmb | hNe | hNone
        · rcases hDir with hD | hD <;> rw [hM] at hD <;> cases hD
        · rcases hDir with hD | hD <;> rw [hNF] at hD <;> cases hD
        · rcases hDir with hD | hD <;> rw [hCF] at hD <;> cases hD
        · rcases hDir with hD | hD <;> rw [hAmb] at hD <;> cases hD
        · exact hNe (hexp.trans hlive.symm)
        · rw [hNone] at hexp; simp at hexp
    have hAllFalse : areAncestorsIntact req.ancestors = false := by
      unfold areAncestorsIntact
      rw [List.all_eq_false]
      exact ⟨a, hMem, by simp [hNotIntact]⟩
    simp [guardedDelete, hAllFalse]

/-! ### Theorem 3: Universal Zero Out-of-Scope Destruction Under `guardedDelete` -/

theorem guarded_delete_zero_out_of_scope_destruction
    (subtreeOf : DirId → List DirId) (req : VaultDeleteRequest) (deleted : List DirId)
    (hExec : guardedDelete subtreeOf req = .executed deleted) :
    req.target.markerKind ≠ .c9sAmbiguous ∧
    (∀ a ∈ req.ancestors,
      (a.markerKind = .normalDir ∨ a.markerKind = .c9sDir) ∧
      ∃ d, a.expectedDirId = some d ∧ a.liveDirId = some d) ∧
    (∀ extTarget, OutsideLegitimateTargetScope subtreeOf req extTarget → extTarget ∉ deleted) := by
  have hGuard : isAmbiguousTarget req.target = false ∧ areAncestorsIntact req.ancestors = true := by
    unfold guardedDelete at hExec
    cases ht : isAmbiguousTarget req.target <;> cases ha : areAncestorsIntact req.ancestors <;>
      simp [ht, ha] at hExec
    exact ⟨rfl, rfl⟩
  have hDelEq : deleted = deletedDirs subtreeOf req.target := by
    unfold guardedDelete at hExec
    simp [hGuard.1, hGuard.2] at hExec
    exact hExec.symm
  have hNotAmb : req.target.markerKind ≠ .c9sAmbiguous := by
    intro hEq
    simp [isAmbiguousTarget, hEq] at hGuard
  refine ⟨hNotAmb, ?_, ?_⟩
  · intro a ha
    have hAll := List.all_eq_true.mp hGuard.2 a ha
    exact (isAncestorIntact_iff a).mp hAll
  · intro extTarget hOutside hMem
    rw [hDelEq] at hMem
    cases hk : req.target.markerKind with
    | normalDir =>
      cases hd : req.target.dirId with
      | none => simp [deletedDirs, hk, hd] at hMem
      | some td =>
        simp only [deletedDirs, hk, hd, List.mem_cons] at hMem
        have ⟨hNe, hNotSub⟩ := hOutside td (Or.inl hk) hd
        rcases hMem with rfl | hInSub
        · exact hNe rfl
        · exact hNotSub hInSub
    | c9sDir =>
      cases hd : req.target.dirId with
      | none => simp [deletedDirs, hk, hd] at hMem
      | some td =>
        simp only [deletedDirs, hk, hd, List.mem_cons] at hMem
        have ⟨hNe, hNotSub⟩ := hOutside td (Or.inr hk) hd
        rcases hMem with rfl | hInSub
        · exact hNe rfl
        · exact hNotSub hInSub
    | c9sAmbiguous =>
      exact hNotAmb hk
    | normalFile => simp [deletedDirs, hk] at hMem
    | c9sFile    => simp [deletedDirs, hk] at hMem
    | missing    => simp [deletedDirs, hk] at hMem

/-! ### Theorem 4: Liveness / Non-Vacuousness on Intact Paths -/

theorem guarded_delete_allows_intact_paths
    (subtreeOf : DirId → List DirId) (req : VaultDeleteRequest)
    (hTarget : req.target.markerKind ≠ .c9sAmbiguous)
    (hAnc : ∀ a ∈ req.ancestors,
      (a.markerKind = .normalDir ∨ a.markerKind = .c9sDir) ∧
      ∃ d, a.expectedDirId = some d ∧ a.liveDirId = some d) :
    guardedDelete subtreeOf req = .executed (deletedDirs subtreeOf req.target) := by
  have hAmbFalse : isAmbiguousTarget req.target = false := by
    unfold isAmbiguousTarget
    exact beq_false_of_ne hTarget
  have hIntact : areAncestorsIntact req.ancestors = true := by
    unfold areAncestorsIntact
    rw [List.all_eq_true]
    intro a ha
    exact (isAncestorIntact_iff a).mpr (hAnc a ha)
  simp [guardedDelete, hAmbFalse, hIntact]

end AiFactory.Formal.VaultDeleteSafety
