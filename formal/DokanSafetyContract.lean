/-!
# DokanSafetyContract — Real Bug `A-01` Counterexample, S4-4 Guard, Queue Ownership & Zero Silent Data Loss

Models the separated Dokan handle (`handleOpen`, `handleDirty`) and independent background
retry queue (`pendingQueue` = `_pendingSaves`), using an explicit commit history
`commits : List CommitTarget` (no synthetic constant boolean flag).

Formally proves:
1. `a01_buggy_quota_overwrite_writes_to_replaced_parent_F2` — Constructive counterexample
   reproducing real bug `A-01` (`PlainDrive` line 3133): unconditionally overwriting
   `pending.lastError` on a retainable quota error loses `.parentReplaced`, causing
   `bgRetryOk` to commit directly into the replaced folder `F2` (`.replacedParentF2`).
2. `never_commits_to_replaced_parent_F2` & `all_commits_after_parent_replaced_go_to_root_conflict` —
   Under the fixed `stepDokan` (sticky `.parentReplaced` across transient, rate-limit, and
   quota errors), using the EXACT SAME `bgRetryCommitTarget` function, `.replacedParentF2`
   is mathematically unreachable across ALL `ops : List DokanOp`, and every commit after
   `detectParentReplaced` routes strictly to `.rootConflictRescue`.
3. `no_silent_data_loss` — Once any generation `(latestGen, latestBytes)` with `latestBytes > 0`
   is written, it is ALWAYS either committed in `commits`, held intact (exact byte count) in
   `handleDirty`, held intact (exact byte count) in `pendingQueue`, or explicitly evicted
   with `latestGen ∈ evictedGens ∧ userAlerted = true`.
4. `dispose_handle_preserves_pending_queue` — `disposeHandle` (`CloseFile`) never wipes an
   active background `pendingQueue` entry.
5. `zero_plaintext_when_settled` — Whenever the handle is closed (or clean) and
   `pendingQueue = none`, total held plaintext bytes across handle + queue is `0`.
-/

namespace AiFactory.Formal.DokanSafetyContract

/-- Concrete remote destination of every completed upload commit. -/
inductive CommitTarget where
  | primaryOriginalParent (gen : Nat)
  | replacedParentF2 (gen : Nat)
  | rootConflictRescue (gen : Nat)
  deriving DecidableEq, Repr

def CommitTarget.gen : CommitTarget → Nat
  | .primaryOriginalParent g => g
  | .replacedParentF2 g      => g
  | .rootConflictRescue g    => g

/-- Remote parent folder identity state (S4-4 guard). -/
inductive ParentFolderState where
  | intact
  | replacedByOtherFolder
  deriving DecidableEq, Repr

/-- Sticky error classification stored on a `PendingSave` queue entry. -/
inductive SavedErrorKind where
  | none
  | transient
  | quotaRetainable
  | parentReplaced
  deriving DecidableEq, Repr

/-- Independent background retry queue entry (`_pendingSaves`), separate from handle lifetime. -/
structure PendingQueueEntry where
  gen       : Nat
  bytes     : Nat
  lastError : SavedErrorKind
  deriving DecidableEq, Repr

/-- Full Dokan file + background retry queue state. -/
structure DokanFileState where
  handleOpen   : Bool
  handleDirty  : Option (Nat × Nat)
  pendingQueue : Option PendingQueueEntry
  parentState  : ParentFolderState
  commits      : List CommitTarget
  userAlerted  : Bool
  evictedGen   : Option Nat
  evictedGens  : List Nat
  latestGen    : Nat
  latestBytes  : Nat
  deriving DecidableEq, Repr

/-- Operations that may occur in any interleaved order. -/
inductive DokanOp where
  | writeRam (bytes : Nat)
  | reopenHandle
  | detectParentReplaced
  | flushOk
  | flushTransientError
  | cleanupOk
  | cleanupTransferToQueue
  | cleanupTransientError
  | cleanupParentReplaced
  | bgRetryOk
  | bgRetryRateLimited
  | bgRetryTransientError
  | bgRetryQuotaError
  | bgRetryFatalErrorWithAlert
  | evictOverCapWithAlert
  | disposeHandle
  deriving DecidableEq, Repr

/-- Initial clean state with an open handle and empty retry queue. -/
def initialDokanState : DokanFileState :=
  { handleOpen   := true
    handleDirty  := none
    pendingQueue := none
    parentState  := .intact
    commits      := []
    userAlerted  := false
    evictedGen   := none
    evictedGens  := []
    latestGen    := 0
    latestBytes  := 0 }

/-- Total plaintext bytes currently retained in RAM across handle + background queue. -/
def heldPlaintextBytes (s : DokanFileState) : Nat :=
  (match s.handleDirty with | some (_, b) => b | none => 0) +
  (match s.pendingQueue with | some e => e.bytes | none => 0)

/-- Shared commit-routing rule for background retries (used identically by BOTH the buggy
    `A-01` model and the fixed model!).
    When `lastError = .parentReplaced`, the upload diverts to `.rootConflictRescue`.
    When `lastError ≠ .parentReplaced` while `parentState = .replacedByOtherFolder`,
    the path resolution writes into the replaced folder `F2` (`.replacedParentF2`). -/
def bgRetryCommitTarget (parentState : ParentFolderState) (lastError : SavedErrorKind) (gen : Nat) :
    CommitTarget :=
  match lastError, parentState with
  | .parentReplaced, _                      => .rootConflictRescue gen
  | _,               .replacedByOtherFolder => .replacedParentF2 gen
  | _,               .intact                => .primaryOriginalParent gen

/-- Direct handle-commit destination (when parent replacement is checked live on handle). -/
def handleCommitTarget (parentState : ParentFolderState) (gen : Nat) : CommitTarget :=
  match parentState with
  | .intact                => .primaryOriginalParent gen
  | .replacedByOtherFolder => .rootConflictRescue gen

/-- Sticky error update helper (fixed behavior): `.parentReplaced` is NEVER overwritten. -/
def updateSavedErrorSticky (prev next : SavedErrorKind) : SavedErrorKind :=
  match prev with
  | .parentReplaced => .parentReplaced
  | _               => next

/-- Fixed single-step Dokan + `_pendingSaves` transition. -/
def stepDokan (s : DokanFileState) (op : DokanOp) : DokanFileState :=
  match op with
  | .writeRam bytes =>
      if s.handleOpen && bytes > 0 then
        let nextGen := s.latestGen + 1
        { s with
          handleDirty := some (nextGen, bytes)
          latestGen   := nextGen
          latestBytes := bytes }
      else
        s
  | .reopenHandle =>
      { s with handleOpen := true }
  | .detectParentReplaced =>
      { s with
        parentState  := .replacedByOtherFolder
        pendingQueue := s.pendingQueue.map (fun e => { e with lastError := .parentReplaced }) }
  | .flushOk =>
      if s.handleOpen then
        match s.handleDirty with
        | some (g, _) =>
            { s with
              handleDirty := none
              commits     := handleCommitTarget s.parentState g :: s.commits }
        | none => s
      else
        s
  | .flushTransientError =>
      s
  | .cleanupOk =>
      if s.handleOpen then
        match s.handleDirty with
        | some (g, _) =>
            { s with
              handleOpen  := false
              handleDirty := none
              commits     := handleCommitTarget s.parentState g :: s.commits }
        | none =>
            { s with handleOpen := false }
      else
        s
  | .cleanupTransferToQueue =>
      if s.handleOpen then
        match s.handleDirty with
        | some (g, b) =>
            let err := match s.parentState with
              | .replacedByOtherFolder => SavedErrorKind.parentReplaced
              | .intact                => SavedErrorKind.none
            { s with
              handleOpen   := false
              handleDirty  := none
              pendingQueue := some { gen := g, bytes := b, lastError := err } }
        | none =>
            { s with handleOpen := false }
      else
        s
  | .cleanupTransientError =>
      if s.handleOpen then
        match s.handleDirty with
        | some (g, b) =>
            let err := match s.parentState with
              | .replacedByOtherFolder => SavedErrorKind.parentReplaced
              | .intact                => SavedErrorKind.transient
            { s with
              handleOpen   := false
              handleDirty  := none
              pendingQueue := some { gen := g, bytes := b, lastError := err } }
        | none =>
            { s with handleOpen := false }
      else
        s
  | .cleanupParentReplaced =>
      if s.handleOpen then
        match s.handleDirty with
        | some (g, b) =>
            { s with
              handleOpen   := false
              handleDirty  := none
              parentState  := .replacedByOtherFolder
              pendingQueue := some { gen := g, bytes := b, lastError := .parentReplaced } }
        | none =>
            { s with
              handleOpen   := false
              parentState  := .replacedByOtherFolder
              pendingQueue := s.pendingQueue.map (fun e => { e with lastError := .parentReplaced }) }
      else
        { s with
          parentState  := .replacedByOtherFolder
          pendingQueue := s.pendingQueue.map (fun e => { e with lastError := .parentReplaced }) }
  | .bgRetryOk =>
      match s.pendingQueue with
      | some e =>
          { s with
            pendingQueue := none
            commits      := bgRetryCommitTarget s.parentState e.lastError e.gen :: s.commits }
      | none => s
  | .bgRetryRateLimited =>
      match s.pendingQueue with
      | some e =>
          { s with pendingQueue := some { e with lastError := updateSavedErrorSticky e.lastError .transient } }
      | none => s
  | .bgRetryTransientError =>
      match s.pendingQueue with
      | some e =>
          { s with pendingQueue := some { e with lastError := updateSavedErrorSticky e.lastError .transient } }
      | none => s
  | .bgRetryQuotaError =>
      match s.pendingQueue with
      | some e =>
          { s with pendingQueue := some { e with lastError := updateSavedErrorSticky e.lastError .quotaRetainable } }
      | none => s
  | .bgRetryFatalErrorWithAlert =>
      match s.pendingQueue with
      | some e =>
          { s with
            pendingQueue := none
            userAlerted  := true
            evictedGen   := some e.gen
            evictedGens  := e.gen :: s.evictedGens }
      | none => s
  | .evictOverCapWithAlert =>
      match s.pendingQueue with
      | some e =>
          { s with
            pendingQueue := none
            userAlerted  := true
            evictedGen   := some e.gen
            evictedGens  := e.gen :: s.evictedGens }
      | none => s
  | .disposeHandle =>
      -- Closing/disposing the OS handle NEVER discards an active background `_pendingSaves` entry.
      match s.handleDirty with
      | some (g, _) =>
          { s with
            handleOpen  := false
            handleDirty := none
            userAlerted := true
            evictedGen  := some g
            evictedGens := g :: s.evictedGens }
      | none =>
          { s with handleOpen := false }

/-- **Buggy `A-01` Transition (`PlainDrive` line 3133)**:
    Identical to `stepDokan` EXCEPT `bgRetryQuotaError` unconditionally overwrites
    `e.lastError := .quotaRetainable`, erasing `.parentReplaced`! -/
def stepDokanBuggyA01 (s : DokanFileState) (op : DokanOp) : DokanFileState :=
  match op with
  | .bgRetryQuotaError =>
      match s.pendingQueue with
      | some e =>
          { s with pendingQueue := some { e with lastError := .quotaRetainable } }
      | none => s
  | other => stepDokan s other

def runDokanOps (s : DokanFileState) (ops : List DokanOp) : DokanFileState :=
  ops.foldl stepDokan s

def runDokanOpsBuggyA01 (s : DokanFileState) (ops : List DokanOp) : DokanFileState :=
  ops.foldl stepDokanBuggyA01 s

theorem runDokanOps_append (s : DokanFileState) (u v : List DokanOp) :
    runDokanOps s (u ++ v) = runDokanOps (runDokanOps s u) v := by
  simp [runDokanOps, List.foldl_append]

/-! ### Theorem 1: Constructive Counterexample for Real Bug `A-01` -/

/-- Exact reproduction of `PlainDrive` line 3133 (`A-01`):
    `writeRam 4096 → cleanupParentReplaced → bgRetryQuotaError → bgRetryOk`
    erases `.parentReplaced` and commits generation `1` into the replaced folder `F2`! -/
theorem a01_buggy_quota_overwrite_writes_to_replaced_parent_F2 :
    let trace : List DokanOp :=
      [ .writeRam 4096
      , .cleanupParentReplaced
      , .bgRetryQuotaError
      , .bgRetryOk ]
    let finalState := runDokanOpsBuggyA01 initialDokanState trace
    .replacedParentF2 1 ∈ finalState.commits := by
  decide

/-! ### Core Inductive Invariant for Fixed `stepDokan` -/

/-- Zero silent data loss disposition for the latest written generation `(latestGen, latestBytes)`. -/
def SafeLatestDisposition (s : DokanFileState) : Prop :=
  s.latestBytes > 0 →
    (∃ c ∈ s.commits, c.gen = s.latestGen) ∨
    s.handleDirty = some (s.latestGen, s.latestBytes) ∨
    (∃ e, s.pendingQueue = some e ∧ e.gen = s.latestGen ∧ e.bytes = s.latestBytes) ∨
    (s.latestGen ∈ s.evictedGens ∧ s.userAlerted = true)

structure DokanInvariant (s : DokanFileState) : Prop where
  noReplacedParentCommits : ∀ g, .replacedParentF2 g ∉ s.commits
  replacedParentQueueTag  : s.parentState = .replacedByOtherFolder →
                              ∀ e, s.pendingQueue = some e → e.lastError = .parentReplaced
  closedImpliesClean      : s.handleOpen = false → s.handleDirty = none
  dirtyMatchesLatest      : ∀ g b, s.handleDirty = some (g, b) → g = s.latestGen ∧ b = s.latestBytes
  safeLatest              : SafeLatestDisposition s

theorem initialDokanState_invariant : DokanInvariant initialDokanState := by
  refine ⟨?_, ?_, ?_, ?_, ?_⟩
  · intro g h; simp [initialDokanState] at h
  · intro hp; simp [initialDokanState] at hp
  · intro ho; simp [initialDokanState] at ho
  · intro g b hd; simp [initialDokanState] at hd
  · intro hb; simp [initialDokanState] at hb

theorem stepDokan_preserves_invariant (s : DokanFileState) (op : DokanOp)
    (inv : DokanInvariant s) : DokanInvariant (stepDokan s op) := by
  cases op with
  | writeRam bytes =>
    by_cases hCond : (s.handleOpen && decide (bytes > 0)) = true
    · have hOpen : s.handleOpen = true := by
        simp only [Bool.and_eq_true] at hCond
        exact hCond.1
      simp only [stepDokan, hCond, ↓reduceIte]
      refine ⟨inv.noReplacedParentCommits, inv.replacedParentQueueTag, ?_, ?_, ?_⟩
      · intro hF; rw [hOpen] at hF; exact Bool.noConfusion hF
      · intro g b hEq; injection hEq with hPair; injection hPair with hg hb; exact ⟨hg.symm, hb.symm⟩
      · intro _; right; left; rfl
    · have hCondF : (s.handleOpen && decide (bytes > 0)) = false := by
        cases hc : (s.handleOpen && decide (bytes > 0)) with
        | false => rfl
        | true => exact absurd hc hCond
      simpa [stepDokan, hCondF] using inv
  | reopenHandle =>
    simp only [stepDokan]
    refine ⟨inv.noReplacedParentCommits, inv.replacedParentQueueTag, ?_, inv.dirtyMatchesLatest, inv.safeLatest⟩
    intro hF; exact Bool.noConfusion hF
  | detectParentReplaced =>
    simp only [stepDokan]
    refine ⟨inv.noReplacedParentCommits, ?_, inv.closedImpliesClean, inv.dirtyMatchesLatest, ?_⟩
    · intro _ e he
      cases hq : s.pendingQueue with
      | none => simp [hq] at he
      | some e0 =>
        simp [hq] at he
        rw [← he]
    · intro hb
      rcases inv.safeLatest hb with hCom | hDir | ⟨e0, hq, hg, hbt⟩ | hEv
      · left; exact hCom
      · right; left; exact hDir
      · right; right; left
        exact ⟨{ e0 with lastError := .parentReplaced }, by simp [hq], hg, hbt⟩
      · right; right; right; exact hEv
  | flushOk =>
    cases ho : s.handleOpen with
    | false => simpa [stepDokan, ho] using inv
    | true =>
      cases hd : s.handleDirty with
      | none => simpa [stepDokan, ho, hd] using inv
      | some gb =>
        rcases gb with ⟨g, b⟩
        have ⟨hg, _⟩ := inv.dirtyMatchesLatest g b hd
        simp only [stepDokan, ho, ↓reduceIte, hd]
        refine ⟨?_, inv.replacedParentQueueTag, ?_, ?_, ?_⟩
        · intro g' hMem
          simp only [List.mem_cons] at hMem
          rcases hMem with hHead | hTail
          · cases hp : s.parentState <;> simp [handleCommitTarget, hp] at hHead
          · exact inv.noReplacedParentCommits g' hTail
        · intro _; rfl
        · intro _ _ h; simp at h
        · intro _
          left
          refine ⟨handleCommitTarget s.parentState g, by simp, ?_⟩
          cases hp : s.parentState <;> simp [handleCommitTarget, CommitTarget.gen, hg]
  | flushTransientError =>
    simpa [stepDokan] using inv
  | cleanupOk =>
    cases ho : s.handleOpen with
    | false => simpa [stepDokan, ho] using inv
    | true =>
      cases hd : s.handleDirty with
      | none =>
        simp only [stepDokan, ho, ↓reduceIte, hd]
        refine ⟨inv.noReplacedParentCommits, inv.replacedParentQueueTag, ?_, ?_, ?_⟩
        · intro _; rfl
        · intro _ _ h; simp at h
        · simpa [SafeLatestDisposition, hd] using inv.safeLatest
      | some gb =>
        rcases gb with ⟨g, b⟩
        have ⟨hg, _⟩ := inv.dirtyMatchesLatest g b hd
        simp only [stepDokan, ho, ↓reduceIte, hd]
        refine ⟨?_, inv.replacedParentQueueTag, ?_, ?_, ?_⟩
        · intro g' hMem
          simp only [List.mem_cons] at hMem
          rcases hMem with hHead | hTail
          · cases hp : s.parentState <;> simp [handleCommitTarget, hp] at hHead
          · exact inv.noReplacedParentCommits g' hTail
        · intro _; rfl
        · intro _ _ h; simp at h
        · intro _
          left
          refine ⟨handleCommitTarget s.parentState g, by simp, ?_⟩
          cases hp : s.parentState <;> simp [handleCommitTarget, CommitTarget.gen, hg]
  | cleanupTransferToQueue =>
    cases ho : s.handleOpen with
    | false => simpa [stepDokan, ho] using inv
    | true =>
      cases hd : s.handleDirty with
      | none =>
        simp only [stepDokan, ho, ↓reduceIte, hd]
        refine ⟨inv.noReplacedParentCommits, inv.replacedParentQueueTag, ?_, ?_, ?_⟩
        · intro _; rfl
        · intro _ _ h; simp at h
        · simpa [SafeLatestDisposition, hd] using inv.safeLatest
      | some gb =>
        rcases gb with ⟨g, b⟩
        have ⟨hg, hb⟩ := inv.dirtyMatchesLatest g b hd
        simp only [stepDokan, ho, ↓reduceIte, hd]
        refine ⟨inv.noReplacedParentCommits, ?_, ?_, ?_, ?_⟩
        · intro hp e he
          simp only [Option.some.injEq] at he
          rw [← he, hp]
        · intro _; rfl
        · intro _ _ h; simp at h
        · intro _
          right; right; left
          exact ⟨_, rfl, hg, hb⟩
  | cleanupTransientError =>
    cases ho : s.handleOpen with
    | false => simpa [stepDokan, ho] using inv
    | true =>
      cases hd : s.handleDirty with
      | none =>
        simp only [stepDokan, ho, ↓reduceIte, hd]
        refine ⟨inv.noReplacedParentCommits, inv.replacedParentQueueTag, ?_, ?_, ?_⟩
        · intro _; rfl
        · intro _ _ h; simp at h
        · simpa [SafeLatestDisposition, hd] using inv.safeLatest
      | some gb =>
        rcases gb with ⟨g, b⟩
        have ⟨hg, hb⟩ := inv.dirtyMatchesLatest g b hd
        simp only [stepDokan, ho, ↓reduceIte, hd]
        refine ⟨inv.noReplacedParentCommits, ?_, ?_, ?_, ?_⟩
        · intro hp e he
          simp only [Option.some.injEq] at he
          rw [← he, hp]
        · intro _; rfl
        · intro _ _ h; simp at h
        · intro _
          right; right; left
          exact ⟨_, rfl, hg, hb⟩
  | cleanupParentReplaced =>
    cases ho : s.handleOpen with
    | false =>
      simp only [stepDokan, ho, Bool.false_eq_true, ↓reduceIte]
      refine ⟨inv.noReplacedParentCommits, ?_, fun _ => inv.closedImpliesClean ho, inv.dirtyMatchesLatest, ?_⟩
      · intro _ e he
        cases hq : s.pendingQueue with
        | none => simp [hq] at he
        | some e0 => simp [hq] at he; rw [← he]
      · intro hb
        rcases inv.safeLatest hb with hCom | hDir | ⟨e0, hq, hg, hbt⟩ | hEv
        · left; exact hCom
        · right; left; exact hDir
        · right; right; left; exact ⟨{ e0 with lastError := .parentReplaced }, by simp [hq], hg, hbt⟩
        · right; right; right; exact hEv
    | true =>
      cases hd : s.handleDirty with
      | none =>
        simp only [stepDokan, ho, ↓reduceIte, hd]
        refine ⟨inv.noReplacedParentCommits, ?_, ?_, ?_, ?_⟩
        · intro _ e he
          cases hq : s.pendingQueue with
          | none => simp [hq] at he
          | some e0 => simp [hq] at he; rw [← he]
        · intro _; rfl
        · intro _ _ h; simp at h
        · intro hb
          rcases inv.safeLatest hb with hCom | hDir | ⟨e0, hq, hg, hbt⟩ | hEv
          · left; exact hCom
          · rw [hd] at hDir; simp at hDir
          · right; right; left; exact ⟨{ e0 with lastError := .parentReplaced }, by simp [hq], hg, hbt⟩
          · right; right; right; exact hEv
      | some gb =>
        rcases gb with ⟨g, b⟩
        have ⟨hg, hb⟩ := inv.dirtyMatchesLatest g b hd
        simp only [stepDokan, ho, ↓reduceIte, hd]
        refine ⟨inv.noReplacedParentCommits, ?_, ?_, ?_, ?_⟩
        · intro _ e he; simp at he; rw [← he]
        · intro _; rfl
        · intro _ _ h; simp at h
        · intro _; right; right; left; exact ⟨_, rfl, hg, hb⟩
  | bgRetryOk =>
    cases hq : s.pendingQueue with
    | none => simpa [stepDokan, hq] using inv
    | some e =>
      simp only [stepDokan, hq]
      refine ⟨?_, ?_, inv.closedImpliesClean, inv.dirtyMatchesLatest, ?_⟩
      · intro g' hMem
        simp only [List.mem_cons] at hMem
        rcases hMem with hHead | hTail
        · cases hp : s.parentState with
          | intact =>
            cases herr : e.lastError <;> simp [bgRetryCommitTarget, hp, herr] at hHead
          | replacedByOtherFolder =>
            have hTag : e.lastError = .parentReplaced := inv.replacedParentQueueTag hp e hq
            simp [bgRetryCommitTarget, hp, hTag] at hHead
        · exact inv.noReplacedParentCommits g' hTail
      · intro _ _ h; simp at h
      · intro hb
        rcases inv.safeLatest hb with hCom | hDir | ⟨e0, hq0, hg0, _⟩ | hEv
        · left
          rcases hCom with ⟨c, hc, hcg⟩
          exact ⟨c, List.mem_cons_of_mem _ hc, hcg⟩
        · right; left; exact hDir
        · rw [hq] at hq0
          injection hq0 with hEq
          subst hEq
          left
          refine ⟨bgRetryCommitTarget s.parentState e.lastError e.gen, by simp, ?_⟩
          cases hp : s.parentState <;> cases herr : e.lastError <;>
            simp [bgRetryCommitTarget, CommitTarget.gen, hg0]
        · right; right; right; exact hEv
  | bgRetryRateLimited =>
    cases hq : s.pendingQueue with
    | none => simpa [stepDokan, hq] using inv
    | some e =>
      simp only [stepDokan, hq]
      refine ⟨inv.noReplacedParentCommits, ?_, inv.closedImpliesClean, inv.dirtyMatchesLatest, ?_⟩
      · intro hp e' he'
        have hTag := inv.replacedParentQueueTag hp e hq
        simp only [Option.some.injEq] at he'
        rw [← he', hTag]; rfl
      · intro hb
        rcases inv.safeLatest hb with hCom | hDir | ⟨e0, hq0, hg0, hb0⟩ | hEv
        · left; exact hCom
        · right; left; exact hDir
        · rw [hq] at hq0; injection hq0 with hEq; subst hEq
          right; right; left; exact ⟨_, rfl, hg0, hb0⟩
        · right; right; right; exact hEv
  | bgRetryTransientError =>
    cases hq : s.pendingQueue with
    | none => simpa [stepDokan, hq] using inv
    | some e =>
      simp only [stepDokan, hq]
      refine ⟨inv.noReplacedParentCommits, ?_, inv.closedImpliesClean, inv.dirtyMatchesLatest, ?_⟩
      · intro hp e' he'
        have hTag := inv.replacedParentQueueTag hp e hq
        simp only [Option.some.injEq] at he'
        rw [← he', hTag]; rfl
      · intro hb
        rcases inv.safeLatest hb with hCom | hDir | ⟨e0, hq0, hg0, hb0⟩ | hEv
        · left; exact hCom
        · right; left; exact hDir
        · rw [hq] at hq0; injection hq0 with hEq; subst hEq
          right; right; left; exact ⟨_, rfl, hg0, hb0⟩
        · right; right; right; exact hEv
  | bgRetryQuotaError =>
    cases hq : s.pendingQueue with
    | none => simpa [stepDokan, hq] using inv
    | some e =>
      simp only [stepDokan, hq]
      refine ⟨inv.noReplacedParentCommits, ?_, inv.closedImpliesClean, inv.dirtyMatchesLatest, ?_⟩
      · intro hp e' he'
        have hTag := inv.replacedParentQueueTag hp e hq
        simp only [Option.some.injEq] at he'
        rw [← he', hTag]; rfl
      · intro hb
        rcases inv.safeLatest hb with hCom | hDir | ⟨e0, hq0, hg0, hb0⟩ | hEv
        · left; exact hCom
        · right; left; exact hDir
        · rw [hq] at hq0; injection hq0 with hEq; subst hEq
          right; right; left; exact ⟨_, rfl, hg0, hb0⟩
        · right; right; right; exact hEv
  | bgRetryFatalErrorWithAlert =>
    cases hq : s.pendingQueue with
    | none => simpa [stepDokan, hq] using inv
    | some e =>
      simp only [stepDokan, hq]
      refine ⟨inv.noReplacedParentCommits, ?_, inv.closedImpliesClean, inv.dirtyMatchesLatest, ?_⟩
      · intro _ _ h; simp at h
      · intro hb
        rcases inv.safeLatest hb with hCom | hDir | ⟨e0, hq0, hg0, _⟩ | ⟨hEvMem, _⟩
        · left; exact hCom
        · right; left; exact hDir
        · rw [hq] at hq0; injection hq0 with hEq; subst hEq
          right; right; right; exact ⟨by simp [hg0], rfl⟩
        · right; right; right; exact ⟨List.mem_cons_of_mem _ hEvMem, rfl⟩
  | evictOverCapWithAlert =>
    cases hq : s.pendingQueue with
    | none => simpa [stepDokan, hq] using inv
    | some e =>
      simp only [stepDokan, hq]
      refine ⟨inv.noReplacedParentCommits, ?_, inv.closedImpliesClean, inv.dirtyMatchesLatest, ?_⟩
      · intro _ _ h; simp at h
      · intro hb
        rcases inv.safeLatest hb with hCom | hDir | ⟨e0, hq0, hg0, _⟩ | ⟨hEvMem, _⟩
        · left; exact hCom
        · right; left; exact hDir
        · rw [hq] at hq0; injection hq0 with hEq; subst hEq
          right; right; right; exact ⟨by simp [hg0], rfl⟩
        · right; right; right; exact ⟨List.mem_cons_of_mem _ hEvMem, rfl⟩
  | disposeHandle =>
    cases hd : s.handleDirty with
    | none =>
      simp only [stepDokan, hd]
      refine ⟨inv.noReplacedParentCommits, inv.replacedParentQueueTag, ?_, ?_, ?_⟩
      · intro _; rfl
      · intro _ _ h; simp at h
      · simpa [SafeLatestDisposition, hd] using inv.safeLatest
    | some gb =>
      rcases gb with ⟨g, b⟩
      have ⟨hg, _⟩ := inv.dirtyMatchesLatest g b hd
      simp only [stepDokan, hd]
      refine ⟨inv.noReplacedParentCommits, inv.replacedParentQueueTag, ?_, ?_, ?_⟩
      · intro _; rfl
      · intro _ _ h; simp at h
      · intro _; right; right; right; exact ⟨by simp [hg], rfl⟩

theorem runDokanOps_preserves_invariant (ops : List DokanOp) :
    ∀ s, DokanInvariant s → DokanInvariant (runDokanOps s ops) := by
  induction ops with
  | nil => intro s inv; exact inv
  | cons op rest ih =>
    intro s inv
    exact ih (stepDokan s op) (stepDokan_preserves_invariant s op inv)

/-! ### Theorem 2: S4-4 Guard — Zero Writes to Replaced Parent `F2` & Mandatory Root Rescue -/

theorem never_commits_to_replaced_parent_F2 (ops : List DokanOp) :
    ∀ g, .replacedParentF2 g ∉ (runDokanOps initialDokanState ops).commits :=
  (runDokanOps_preserves_invariant ops initialDokanState initialDokanState_invariant).noReplacedParentCommits

private theorem stepDokan_parentReplaced_sticky (s : DokanFileState) (op : DokanOp)
    (hp : s.parentState = .replacedByOtherFolder) :
    (stepDokan s op).parentState = .replacedByOtherFolder := by
  cases op with
  | writeRam bytes =>
    by_cases hCond : (s.handleOpen && decide (bytes > 0)) = true
    · simp [stepDokan, hCond, hp]
    · have hF : (s.handleOpen && decide (bytes > 0)) = false := by
        cases hc : (s.handleOpen && decide (bytes > 0)) with
        | false => rfl
        | true => exact absurd hc hCond
      simp [stepDokan, hF, hp]
  | reopenHandle => simp [stepDokan, hp]
  | detectParentReplaced => rfl
  | flushOk =>
    cases ho : s.handleOpen <;> cases hd : s.handleDirty <;> simp [stepDokan, ho, hd, hp]
  | flushTransientError => exact hp
  | cleanupOk =>
    cases ho : s.handleOpen <;> cases hd : s.handleDirty <;> simp [stepDokan, ho, hd, hp]
  | cleanupTransferToQueue =>
    cases ho : s.handleOpen <;> cases hd : s.handleDirty <;> simp [stepDokan, ho, hd, hp]
  | cleanupTransientError =>
    cases ho : s.handleOpen <;> cases hd : s.handleDirty <;> simp [stepDokan, ho, hd, hp]
  | cleanupParentReplaced =>
    cases ho : s.handleOpen <;> cases hd : s.handleDirty <;> simp [stepDokan, ho, hd]
  | bgRetryOk =>
    cases hq : s.pendingQueue <;> simp [stepDokan, hq, hp]
  | bgRetryRateLimited =>
    cases hq : s.pendingQueue <;> simp [stepDokan, hq, hp]
  | bgRetryTransientError =>
    cases hq : s.pendingQueue <;> simp [stepDokan, hq, hp]
  | bgRetryQuotaError =>
    cases hq : s.pendingQueue <;> simp [stepDokan, hq, hp]
  | bgRetryFatalErrorWithAlert =>
    cases hq : s.pendingQueue <;> simp [stepDokan, hq, hp]
  | evictOverCapWithAlert =>
    cases hq : s.pendingQueue <;> simp [stepDokan, hq, hp]
  | disposeHandle =>
    cases hd : s.handleDirty <;> simp [stepDokan, hd, hp]

private theorem stepDokan_new_commits_only_root_rescue_when_parent_replaced
    (s : DokanFileState) (op : DokanOp)
    (inv : DokanInvariant s)
    (hp : s.parentState = .replacedByOtherFolder) :
    ∀ c ∈ (stepDokan s op).commits, c ∈ s.commits ∨ (∃ g, c = .rootConflictRescue g) := by
  intro c hc
  cases op with
  | writeRam bytes =>
    by_cases hCond : (s.handleOpen && decide (bytes > 0)) = true
    · left; simpa [stepDokan, hCond] using hc
    · have hF : (s.handleOpen && decide (bytes > 0)) = false := by
        cases h : (s.handleOpen && decide (bytes > 0)) with
        | false => rfl
        | true => exact absurd h hCond
      left; simpa [stepDokan, hF] using hc
  | reopenHandle => left; simpa [stepDokan] using hc
  | detectParentReplaced => left; simpa [stepDokan] using hc
  | flushOk =>
    cases ho : s.handleOpen with
    | false => left; simpa [stepDokan, ho] using hc
    | true =>
      cases hd : s.handleDirty with
      | none => left; simpa [stepDokan, ho, hd] using hc
      | some gb =>
        rcases gb with ⟨g, b⟩
        simp only [stepDokan, ho, ↓reduceIte, hd, List.mem_cons] at hc
        rcases hc with rfl | hTail
        · right; exact ⟨g, by simp [handleCommitTarget, hp]⟩
        · left; exact hTail
  | flushTransientError => left; simpa [stepDokan] using hc
  | cleanupOk =>
    cases ho : s.handleOpen with
    | false => left; simpa [stepDokan, ho] using hc
    | true =>
      cases hd : s.handleDirty with
      | none => left; simpa [stepDokan, ho, hd] using hc
      | some gb =>
        rcases gb with ⟨g, b⟩
        simp only [stepDokan, ho, ↓reduceIte, hd, List.mem_cons] at hc
        rcases hc with rfl | hTail
        · right; exact ⟨g, by simp [handleCommitTarget, hp]⟩
        · left; exact hTail
  | cleanupTransferToQueue =>
    cases ho : s.handleOpen <;> cases hd : s.handleDirty <;> (left; simpa [stepDokan, ho, hd] using hc)
  | cleanupTransientError =>
    cases ho : s.handleOpen <;> cases hd : s.handleDirty <;> (left; simpa [stepDokan, ho, hd] using hc)
  | cleanupParentReplaced =>
    cases ho : s.handleOpen <;> cases hd : s.handleDirty <;> (left; simpa [stepDokan, ho, hd] using hc)
  | bgRetryOk =>
    cases hq : s.pendingQueue with
    | none => left; simpa [stepDokan, hq] using hc
    | some e =>
      simp only [stepDokan, hq, List.mem_cons] at hc
      rcases hc with rfl | hTail
      · have hTag := inv.replacedParentQueueTag hp e hq
        right; exact ⟨e.gen, by simp [bgRetryCommitTarget, hTag]⟩
      · left; exact hTail
  | bgRetryRateLimited =>
    cases hq : s.pendingQueue <;> (left; simpa [stepDokan, hq] using hc)
  | bgRetryTransientError =>
    cases hq : s.pendingQueue <;> (left; simpa [stepDokan, hq] using hc)
  | bgRetryQuotaError =>
    cases hq : s.pendingQueue <;> (left; simpa [stepDokan, hq] using hc)
  | bgRetryFatalErrorWithAlert =>
    cases hq : s.pendingQueue <;> (left; simpa [stepDokan, hq] using hc)
  | evictOverCapWithAlert =>
    cases hq : s.pendingQueue <;> (left; simpa [stepDokan, hq] using hc)
  | disposeHandle =>
    cases hd : s.handleDirty <;> (left; simpa [stepDokan, hd] using hc)

private theorem runDokanOps_new_commits_only_root_rescue
    (post : List DokanOp) :
    ∀ s, DokanInvariant s → s.parentState = .replacedByOtherFolder →
      ∀ c ∈ (runDokanOps s post).commits, c ∈ s.commits ∨ (∃ g, c = .rootConflictRescue g) := by
  induction post with
  | nil =>
    intro s _ _ c hc; left; exact hc
  | cons op rest ih =>
    intro s inv hp c hc
    have inv' := stepDokan_preserves_invariant s op inv
    have hp' := stepDokan_parentReplaced_sticky s op hp
    rcases ih (stepDokan s op) inv' hp' c hc with hPrev | hRescue
    · exact stepDokan_new_commits_only_root_rescue_when_parent_replaced s op inv hp c hPrev
    · right; exact hRescue

/-- Every commit appended at any point after `detectParentReplaced` routes strictly to
    `.rootConflictRescue` (never `.primaryOriginalParent` and never `.replacedParentF2`). -/
theorem all_commits_after_parent_replaced_go_to_root_conflict (pre post : List DokanOp) :
    let sMid := runDokanOps initialDokanState (pre ++ [.detectParentReplaced])
    let sEnd := runDokanOps sMid post
    ∀ c ∈ sEnd.commits, c ∈ sMid.commits ∨ (∃ g, c = .rootConflictRescue g) := by
  intro sMid sEnd c hc
  have invMid : DokanInvariant sMid :=
    runDokanOps_preserves_invariant (pre ++ [.detectParentReplaced])
      initialDokanState initialDokanState_invariant
  have hpMid : sMid.parentState = .replacedByOtherFolder := by
    simp [sMid, runDokanOps_append, runDokanOps, stepDokan]
  exact runDokanOps_new_commits_only_root_rescue post sMid invMid hpMid c hc

/-! ### Theorem 3: Zero Silent Data Loss (Exact Byte & Generation Preservation) -/

theorem no_silent_data_loss (ops : List DokanOp) :
    SafeLatestDisposition (runDokanOps initialDokanState ops) :=
  (runDokanOps_preserves_invariant ops initialDokanState initialDokanState_invariant).safeLatest

/-! ### Theorem 4: Separated Handle / Queue Ownership (`disposeHandle` Preserves `_pendingSaves`) -/

theorem dispose_handle_preserves_pending_queue (s : DokanFileState) :
    (stepDokan s .disposeHandle).pendingQueue = s.pendingQueue ∧
    (stepDokan s .disposeHandle).handleOpen = false := by
  cases hd : s.handleDirty <;> simp [stepDokan, hd]

/-! ### Theorem 5: Zero Plaintext in RAM When Settled -/

theorem zero_plaintext_when_settled (ops : List DokanOp) :
    let s := runDokanOps initialDokanState ops
    ((s.handleOpen = false ∨ s.handleDirty = none) ∧ s.pendingQueue = none) →
    heldPlaintextBytes s = 0 := by
  dsimp only
  intro ⟨hHandle, hQueue⟩
  have inv := runDokanOps_preserves_invariant ops initialDokanState initialDokanState_invariant
  have hDirtyNone : (runDokanOps initialDokanState ops).handleDirty = none := by
    rcases hHandle with hClosed | hNone
    · exact inv.closedImpliesClean hClosed
    · exact hNone
  simp [heldPlaintextBytes, hDirtyNone, hQueue]

/-! ## Part 2: Parent-ID-Bound `PendingSave` Across Transient Failure & Cache Refresh (`Astra A-01`)

Models the scenario where a write starts against parent folder `F1`, fails with a transient
network/rate-limit error (offline / HTTP 429) and is parked in `PendingSave`, and before retry
the remote parent folder `F1` is replaced by a different folder `F2` with the same name AND
the local directory cache is refreshed to resolve that path to `F2`.

- `a01_buggy_dropped_parent_id_after_transient_fail_writes_to_F2` — Constructive (`rfl`)
  counterexample: when `PendingSave` drops `expectedParentId` and resolves the destination on
  retry purely by name lookup (`cachedParentId`), `TransientError → ReplaceParent F1 F2 →
  RefreshCache → RetryFlush` commits directly into the replaced folder `F2`.
- `bound_parent_id_after_transient_fail_rescues_to_root_never_F2` — When `PendingSave` retains
  the `expectedParentId` bound at write start and verifies it against `liveParentId` on retry
  and conflict-copy save (transitioning to sticky `.parentReplaced` on mismatch and routing
  exclusively to root rescue), across ALL arbitrary sequences of transient errors, quota errors,
  cache refreshes, mismatch probes, and further parent replacements, writes to `F2` (and to any
  non-root folder) are strictly `0` and the file is unconditionally rescued to root.
-/

abbrev FolderId := Nat

def folderF1 : FolderId := 1
def folderF2 : FolderId := 2

/-- Concrete destination of a parent-ID-checked commit. -/
inductive ParentBoundCommit where
  | writtenToFolder (fid : FolderId) (gen : Nat)
  | rescuedToRoot (gen : Nat)
  deriving DecidableEq, Repr

/-- `PendingSave` entry carrying an optional write-time `expectedParentId` binding. -/
structure ParentBoundPending where
  gen              : Nat
  expectedParentId : Option FolderId
  lastError        : SavedErrorKind
  deriving DecidableEq, Repr

/-- State of remote parent folder identity, refreshed local path cache, `PendingSave`, and commits. -/
structure ParentBoundState where
  liveParentId   : FolderId
  cachedParentId : FolderId
  pending        : Option ParentBoundPending
  commits        : List ParentBoundCommit
  nextGen        : Nat
  deriving DecidableEq, Repr

/-- Operations covering initial transient failure, remote parent replacement, cache refresh,
    retry errors (offline/429 & quota), parent-ID verification probe, retry flush, and conflict-copy save. -/
inductive ParentBoundOp where
  | writeThenTransientFail
  | replaceParent (newId : FolderId)
  | refreshCache
  | retryTransientFail
  | retryQuotaFail
  | probeParentIdMismatch
  | retryFlush
  | conflictCopySave
  deriving DecidableEq, Repr

/-- Arbitrary interference sequence occurring between parent replacement and final save attempt. -/
inductive RetryInterferenceOp where
  | transientFail
  | quotaFail
  | refreshCache
  | probeParentIdMismatch
  | replaceParentAgain (newId : FolderId)
  deriving DecidableEq, Repr

def RetryInterferenceOp.toParentBoundOp : RetryInterferenceOp → ParentBoundOp
  | .transientFail            => .retryTransientFail
  | .quotaFail                => .retryQuotaFail
  | .refreshCache             => .refreshCache
  | .probeParentIdMismatch    => .probeParentIdMismatch
  | .replaceParentAgain newId => .replaceParent newId

/-- Final upload path: either standard background retry flush or conflict-copy save. -/
inductive FinalSaveOp where
  | retryFlush
  | conflictCopySave
  deriving DecidableEq, Repr

def FinalSaveOp.toParentBoundOp : FinalSaveOp → ParentBoundOp
  | .retryFlush       => .retryFlush
  | .conflictCopySave => .conflictCopySave

def initialParentBoundState : ParentBoundState :=
  { liveParentId   := folderF1
    cachedParentId := folderF1
    pending        := none
    commits        := []
    nextGen        := 1 }

/-- Drive folder IDs are globally unique and never reused when a same-name folder is recreated. -/
def nextReplacedFolderId (current requested : FolderId) : FolderId :=
  if requested > current then requested else current + 1

/-- Shared commit-target resolution used identically by BOTH the buggy and fixed models.
    - If `.parentReplaced` is set, always rescues to root.
    - If `expectedParentId = some expId`, checks live parent identity: mismatch rescues to root,
      match commits to `liveParentId`.
    - If `expectedParentId = none` (buggy model dropped the ID), falls back to name-based
      cache lookup (`cachedParentId`). -/
def resolveParentBoundCommit (s : ParentBoundState) (e : ParentBoundPending) : ParentBoundCommit :=
  match e.lastError, e.expectedParentId with
  | .parentReplaced, _ =>
      .rescuedToRoot e.gen
  | _, some expId =>
      if s.liveParentId != expId then
        .rescuedToRoot e.gen
      else
        .writtenToFolder s.liveParentId e.gen
  | _, none =>
      .writtenToFolder s.cachedParentId e.gen

/-- Shared transition parameterized ONLY by whether `writeThenTransientFail` binds
    `expectedParentId` (`bindParentId = true` for fixed, `false` for buggy). -/
def stepParentBoundCore (bindParentId : Bool) (s : ParentBoundState) (op : ParentBoundOp) :
    ParentBoundState :=
  match op with
  | .writeThenTransientFail =>
      let boundId := if bindParentId then some s.liveParentId else none
      { s with
        pending := some { gen := s.nextGen, expectedParentId := boundId, lastError := .transient }
        nextGen := s.nextGen + 1 }
  | .replaceParent newId =>
      { s with liveParentId := nextReplacedFolderId s.liveParentId newId }
  | .refreshCache =>
      { s with cachedParentId := s.liveParentId }
  | .retryTransientFail =>
      match s.pending with
      | some e =>
          { s with pending := some { e with lastError := updateSavedErrorSticky e.lastError .transient } }
      | none => s
  | .retryQuotaFail =>
      match s.pending with
      | some e =>
          { s with pending := some { e with lastError := updateSavedErrorSticky e.lastError .quotaRetainable } }
      | none => s
  | .probeParentIdMismatch =>
      match s.pending with
      | some e =>
          match e.expectedParentId with
          | some expId =>
              if s.liveParentId != expId then
                { s with pending := some { e with lastError := .parentReplaced } }
              else
                s
          | none => s
      | none => s
  | .retryFlush =>
      match s.pending with
      | some e =>
          { s with
            pending := none
            commits := resolveParentBoundCommit s e :: s.commits }
      | none => s
  | .conflictCopySave =>
      match s.pending with
      | some e =>
          { s with
            pending := none
            commits := resolveParentBoundCommit s e :: s.commits }
      | none => s

def stepParentBoundBuggy (s : ParentBoundState) (op : ParentBoundOp) : ParentBoundState :=
  stepParentBoundCore false s op

def stepParentBoundFixed (s : ParentBoundState) (op : ParentBoundOp) : ParentBoundState :=
  stepParentBoundCore true s op

def runParentBoundBuggy (s : ParentBoundState) (ops : List ParentBoundOp) : ParentBoundState :=
  ops.foldl stepParentBoundBuggy s

def runParentBoundFixed (s : ParentBoundState) (ops : List ParentBoundOp) : ParentBoundState :=
  ops.foldl stepParentBoundFixed s

def countWritesToFolder (fid : FolderId) (commits : List ParentBoundCommit) : Nat :=
  (commits.filter fun c =>
    match c with
    | .writtenToFolder f _ => f == fid
    | .rescuedToRoot _     => false).length

/-- Constructive (`rfl`) counterexample for Astra `A-01` transient-error path:
    Dropping `expectedParentId` on `PendingSave` causes `TransientError → ReplaceParent F1 F2 →
    RefreshCache → RetryFlush` to resolve by name and write generation `1` directly into `F2`! -/
theorem a01_buggy_dropped_parent_id_after_transient_fail_writes_to_F2 :
    let trace : List ParentBoundOp :=
      [ .writeThenTransientFail
      , .replaceParent folderF2
      , .refreshCache
      , .retryFlush ]
    (runParentBoundBuggy initialParentBoundState trace).commits =
      [.writtenToFolder folderF2 1] := rfl

private theorem nextReplacedFolderId_gt (current requested : FolderId) :
    current < nextReplacedFolderId current requested := by
  unfold nextReplacedFolderId
  by_cases h : requested > current
  · simp [h]
  · simp [h]

private theorem runParentBoundFixed_interference_preserves_bound_mismatch
    (midOps : List RetryInterferenceOp) :
    ∀ s : ParentBoundState,
      s.liveParentId > folderF1 →
      s.commits = [] →
      (∃ err : SavedErrorKind,
        s.pending = some { gen := 1, expectedParentId := some folderF1, lastError := err }) →
      let s' := runParentBoundFixed s (midOps.map RetryInterferenceOp.toParentBoundOp)
      s'.liveParentId > folderF1 ∧
      s'.commits = [] ∧
      (∃ err' : SavedErrorKind,
        s'.pending = some { gen := 1, expectedParentId := some folderF1, lastError := err' }) := by
  induction midOps with
  | nil =>
    intro s hGt hCom hPend
    exact ⟨hGt, hCom, hPend⟩
  | cons op rest ih =>
    intro s hGt hCom ⟨err, hPend⟩
    cases op with
    | transientFail =>
      exact ih (stepParentBoundFixed s .retryTransientFail)
        (by simpa [stepParentBoundFixed, stepParentBoundCore, hPend] using hGt)
        (by simpa [stepParentBoundFixed, stepParentBoundCore, hPend] using hCom)
        ⟨updateSavedErrorSticky err .transient,
          by simp [stepParentBoundFixed, stepParentBoundCore, hPend]⟩
    | quotaFail =>
      exact ih (stepParentBoundFixed s .retryQuotaFail)
        (by simpa [stepParentBoundFixed, stepParentBoundCore, hPend] using hGt)
        (by simpa [stepParentBoundFixed, stepParentBoundCore, hPend] using hCom)
        ⟨updateSavedErrorSticky err .quotaRetainable,
          by simp [stepParentBoundFixed, stepParentBoundCore, hPend]⟩
    | refreshCache =>
      exact ih (stepParentBoundFixed s .refreshCache)
        (by simpa [stepParentBoundFixed, stepParentBoundCore] using hGt)
        (by simpa [stepParentBoundFixed, stepParentBoundCore] using hCom)
        ⟨err, by simpa [stepParentBoundFixed, stepParentBoundCore] using hPend⟩
    | probeParentIdMismatch =>
      have hNe : (s.liveParentId != folderF1) = true := by
        have hNotEq : s.liveParentId ≠ folderF1 := Nat.ne_of_gt hGt
        simp [bne, beq_false_of_ne hNotEq]
      exact ih (stepParentBoundFixed s .probeParentIdMismatch)
        (by simpa [stepParentBoundFixed, stepParentBoundCore, hPend, hNe] using hGt)
        (by simpa [stepParentBoundFixed, stepParentBoundCore, hPend, hNe] using hCom)
        ⟨.parentReplaced, by simp [stepParentBoundFixed, stepParentBoundCore, hPend, hNe]⟩
    | replaceParentAgain newId =>
      have hStepGt : nextReplacedFolderId s.liveParentId newId > folderF1 :=
        Nat.lt_trans hGt (nextReplacedFolderId_gt s.liveParentId newId)
      exact ih (stepParentBoundFixed s (.replaceParent newId))
        (by simpa [stepParentBoundFixed, stepParentBoundCore] using hStepGt)
        (by simpa [stepParentBoundFixed, stepParentBoundCore] using hCom)
        ⟨err, by simpa [stepParentBoundFixed, stepParentBoundCore] using hPend⟩

/-- Safety theorem for Astra `A-01`:
    When `PendingSave` retains write-time `expectedParentId` (`folderF1`) and verifies it against
    `liveParentId` on retry flush and conflict-copy save (transitioning to sticky `.parentReplaced`
    on mismatch), across ALL arbitrary sequences `midOps` of transient errors (offline/429),
    quota errors, cache refreshes, mismatch probes, and further parent replacements, followed by
    either `retryFlush` or `conflictCopySave`:
    1. Writes to `folderF2` are strictly `0` (`countWritesToFolder folderF2 sFinal.commits = 0`),
    2. No non-root folder write occurs at all (`∀ fid g, .writtenToFolder fid g ∉ sFinal.commits`),
    3. Generation `1` is unconditionally rescued to root (`sFinal.commits = [.rescuedToRoot 1]`). -/
theorem bound_parent_id_after_transient_fail_rescues_to_root_never_F2
    (midOps : List RetryInterferenceOp) (finalOp : FinalSaveOp) :
    let trace : List ParentBoundOp :=
      [ .writeThenTransientFail
      , .replaceParent folderF2
      , .refreshCache ]
      ++ midOps.map RetryInterferenceOp.toParentBoundOp
      ++ [finalOp.toParentBoundOp]
    let sFinal := runParentBoundFixed initialParentBoundState trace
    countWritesToFolder folderF2 sFinal.commits = 0 ∧
    (∀ fid g, .writtenToFolder fid g ∉ sFinal.commits) ∧
    sFinal.commits = [.rescuedToRoot 1] := by
  dsimp only
  let sPre := runParentBoundFixed initialParentBoundState
    [.writeThenTransientFail, .replaceParent folderF2, .refreshCache]
  have hPre :
      sPre =
      { liveParentId   := folderF2
        cachedParentId := folderF2
        pending        := some { gen := 1, expectedParentId := some folderF1, lastError := .transient }
        commits        := []
        nextGen        := 2 } := rfl
  let sMid := runParentBoundFixed sPre (midOps.map RetryInterferenceOp.toParentBoundOp)
  have hMid :=
    runParentBoundFixed_interference_preserves_bound_mismatch midOps sPre
      (by rw [hPre]; decide)
      (by rw [hPre])
      ⟨.transient, by rw [hPre]⟩
  rcases hMid with ⟨hLiveGt, hComEmpty, ⟨err, hPendMid⟩⟩
  have hFinalEq :
      runParentBoundFixed initialParentBoundState
        ([.writeThenTransientFail, .replaceParent folderF2, .refreshCache]
          ++ midOps.map RetryInterferenceOp.toParentBoundOp
          ++ [finalOp.toParentBoundOp]) =
      stepParentBoundFixed sMid finalOp.toParentBoundOp := by
    simp [sMid, sPre, runParentBoundFixed, List.foldl_append]
  rw [hFinalEq]
  have hNe : (sMid.liveParentId != folderF1) = true := by
    have hNotEq : sMid.liveParentId ≠ folderF1 := Nat.ne_of_gt hLiveGt
    simp [bne, beq_false_of_ne hNotEq]
  have hTarget :
      resolveParentBoundCommit sMid { gen := 1, expectedParentId := some folderF1, lastError := err } =
      .rescuedToRoot 1 := by
    cases err <;> simp [resolveParentBoundCommit, hNe]
  have hCommits : (stepParentBoundFixed sMid finalOp.toParentBoundOp).commits = [.rescuedToRoot 1] := by
    have hP : sMid.pending = some { gen := 1, expectedParentId := some folderF1, lastError := err } := hPendMid
    have hC : sMid.commits = [] := hComEmpty
    cases finalOp <;>
      simp [FinalSaveOp.toParentBoundOp, stepParentBoundFixed, stepParentBoundCore, hP, hTarget, hC]
  refine ⟨?_, ?_, hCommits⟩
  · simp [hCommits, countWritesToFolder]
  · intro fid g hMem
    simp [hCommits] at hMem

/-! ## Part 3: Multi-Generation Pending Queue Conservation (`Astra P0`)

Addresses the single-slot (`Option`) blind spot in Part 1: when `Gen1` is already queued in
`_pendingSaves` and a subsequent `Gen2` also fails transiently, a single-slot queue overwrites and
silently drops `Gen1`. Modeling the queue as `pendingList : List MultiGenEntry`—where earlier
pending entries are demoted to `conflictCopyOnly := true` and retained alongside `Gen2`—proves:

1. `buggy_single_slot_queue_drops_earlier_generation` — Constructive counterexample showing that
   overwriting a single-slot queue when `Gen2` fails silently loses `Gen1` (neither committed,
   nor pending, nor evicted, with `userAlerted = false`).
2. `multi_generation_earlier_pending_marked_conflict_copy_only` — When `Gen2` arrives while `Gen1`
   is pending, `Gen1` is retained in `pendingList` with `conflictCopyOnly = true` alongside `Gen2`.
3. `multi_generation_pending_preserves_all_accepted_edits` — Across ALL arbitrary `ops : List MultiGenOp`,
   EVERY accepted generation `(g, b) ∈ s.acceptedGens` (not just the latest!) is conserved
   (committed/rescued, held intact with exact byte count `b` in `pendingList`, or explicitly
   evicted with `userAlerted = true`), AND zero commits ever target `.replacedParentF2`.
-/

/-- Entry in the multi-generation pending retry queue (`_pendingSaves`). -/
structure MultiGenEntry where
  gen              : Nat
  bytes            : Nat
  conflictCopyOnly : Bool
  lastError        : SavedErrorKind
  deriving DecidableEq, Repr

/-- Multi-generation pending retry state tracking ALL accepted edits across generations. -/
structure MultiGenState where
  acceptedGens : List (Nat × Nat)
  pendingList  : List MultiGenEntry
  commits      : List CommitTarget
  evictedGens  : List Nat
  userAlerted  : Bool
  parentState  : ParentFolderState
  nextGen      : Nat
  deriving DecidableEq, Repr

/-- Operations on the multi-generation pending retry queue. -/
inductive MultiGenOp where
  | acceptEditAndQueueTransient (bytes : Nat)
  | acceptEditAndQueueParentReplaced (bytes : Nat)
  | detectParentReplaced
  | retryHeadOk
  | retryHeadTransientFail
  | retryHeadQuotaFail
  | evictHeadWithAlert
  deriving DecidableEq, Repr

def initialMultiGenState : MultiGenState :=
  { acceptedGens := []
    pendingList  := []
    commits      := []
    evictedGens  := []
    userAlerted  := false
    parentState  := .intact
    nextGen      := 1 }

/-- Commit routing for a multi-generation queue entry: demoted `conflictCopyOnly` entries and
    `.parentReplaced` entries always route to `.rootConflictRescue`. -/
def multiGenCommitTarget (parentState : ParentFolderState) (e : MultiGenEntry) : CommitTarget :=
  if e.conflictCopyOnly then
    .rootConflictRescue e.gen
  else
    bgRetryCommitTarget parentState e.lastError e.gen

private theorem multiGenCommitTarget_gen (parentState : ParentFolderState) (e : MultiGenEntry) :
    (multiGenCommitTarget parentState e).gen = e.gen := by
  unfold multiGenCommitTarget
  cases e.conflictCopyOnly with
  | true => rfl
  | false =>
    cases parentState <;> cases e.lastError <;> rfl

/-- Fixed multi-generation transition: earlier pending generations are demoted to
    `conflictCopyOnly := true` and retained in `pendingList` whenever a newer generation enters. -/
def stepMultiGen (s : MultiGenState) (op : MultiGenOp) : MultiGenState :=
  match op with
  | .acceptEditAndQueueTransient bytes =>
      if bytes > 0 then
        let g := s.nextGen
        let err := match s.parentState with
          | .replacedByOtherFolder => SavedErrorKind.parentReplaced
          | .intact                => SavedErrorKind.transient
        let demoted := s.pendingList.map (fun e => { e with conflictCopyOnly := true })
        let fresh : MultiGenEntry :=
          { gen := g, bytes := bytes, conflictCopyOnly := false, lastError := err }
        { s with
          acceptedGens := (g, bytes) :: s.acceptedGens
          pendingList  := fresh :: demoted
          nextGen      := g + 1 }
      else
        s
  | .acceptEditAndQueueParentReplaced bytes =>
      let demoted := s.pendingList.map (fun e => { e with conflictCopyOnly := true, lastError := .parentReplaced })
      if bytes > 0 then
        let g := s.nextGen
        let fresh : MultiGenEntry :=
          { gen := g, bytes := bytes, conflictCopyOnly := false, lastError := .parentReplaced }
        { s with
          acceptedGens := (g, bytes) :: s.acceptedGens
          pendingList  := fresh :: demoted
          parentState  := .replacedByOtherFolder
          nextGen      := g + 1 }
      else
        { s with
          pendingList := demoted
          parentState := .replacedByOtherFolder }
  | .detectParentReplaced =>
      { s with
        parentState := .replacedByOtherFolder
        pendingList := s.pendingList.map (fun e => { e with lastError := .parentReplaced }) }
  | .retryHeadOk =>
      match s.pendingList with
      | [] => s
      | e :: rest =>
          { s with
            pendingList := rest
            commits     := multiGenCommitTarget s.parentState e :: s.commits }
  | .retryHeadTransientFail =>
      match s.pendingList with
      | [] => s
      | e :: rest =>
          { s with
            pendingList := { e with lastError := updateSavedErrorSticky e.lastError .transient } :: rest }
  | .retryHeadQuotaFail =>
      match s.pendingList with
      | [] => s
      | e :: rest =>
          { s with
            pendingList := { e with lastError := updateSavedErrorSticky e.lastError .quotaRetainable } :: rest }
  | .evictHeadWithAlert =>
      match s.pendingList with
      | [] => s
      | e :: rest =>
          { s with
            pendingList := rest
            evictedGens := e.gen :: s.evictedGens
            userAlerted := true }

/-- Buggy single-slot (`Option`-like) queue transition: queueing a newer generation overwrites
    and silently drops all earlier pending generations! -/
def stepMultiGenBuggySingleSlot (s : MultiGenState) (op : MultiGenOp) : MultiGenState :=
  match op with
  | .acceptEditAndQueueTransient bytes =>
      if bytes > 0 then
        let g := s.nextGen
        let err := match s.parentState with
          | .replacedByOtherFolder => SavedErrorKind.parentReplaced
          | .intact                => SavedErrorKind.transient
        let fresh : MultiGenEntry :=
          { gen := g, bytes := bytes, conflictCopyOnly := false, lastError := err }
        { s with
          acceptedGens := (g, bytes) :: s.acceptedGens
          pendingList  := [fresh]
          nextGen      := g + 1 }
      else
        s
  | .acceptEditAndQueueParentReplaced bytes =>
      if bytes > 0 then
        let g := s.nextGen
        let fresh : MultiGenEntry :=
          { gen := g, bytes := bytes, conflictCopyOnly := false, lastError := .parentReplaced }
        { s with
          acceptedGens := (g, bytes) :: s.acceptedGens
          pendingList  := [fresh]
          parentState  := .replacedByOtherFolder
          nextGen      := g + 1 }
      else
        { s with
          pendingList := s.pendingList.map (fun e => { e with lastError := .parentReplaced })
          parentState := .replacedByOtherFolder }
  | other => stepMultiGen s other

def runMultiGen (s : MultiGenState) (ops : List MultiGenOp) : MultiGenState :=
  ops.foldl stepMultiGen s

def runMultiGenBuggySingleSlot (s : MultiGenState) (ops : List MultiGenOp) : MultiGenState :=
  ops.foldl stepMultiGenBuggySingleSlot s

/-- Constructive counterexample (`Astra P0`): a single-slot queue drops `Gen1` silently when `Gen2`
    fails transiently before `Gen1` is retried (`userAlerted = false`, `Gen1` neither committed,
    nor pending, nor evicted). -/
theorem buggy_single_slot_queue_drops_earlier_generation :
    let trace : List MultiGenOp :=
      [ .acceptEditAndQueueTransient 1024
      , .acceptEditAndQueueTransient 2048
      , .retryHeadOk ]
    let sBuggy := runMultiGenBuggySingleSlot initialMultiGenState trace
    (1, 1024) ∈ sBuggy.acceptedGens ∧
    (∀ c ∈ sBuggy.commits, c.gen ≠ 1) ∧
    (∀ e ∈ sBuggy.pendingList, e.gen ≠ 1) ∧
    1 ∉ sBuggy.evictedGens ∧
    sBuggy.userAlerted = false := by
  decide

/-- When `Gen2` enters the pending queue while `Gen1` is pending, `Gen1` is preserved as
    `conflictCopyOnly = true` alongside `Gen2`, and draining both commits `Gen1` via
    `.rootConflictRescue 1` and `Gen2` via `.primaryOriginalParent 2`. -/
theorem multi_generation_earlier_pending_marked_conflict_copy_only :
    let sQueued := runMultiGen initialMultiGenState
      [ .acceptEditAndQueueTransient 1024
      , .acceptEditAndQueueTransient 2048 ]
    let sDrained := runMultiGen sQueued [ .retryHeadOk, .retryHeadOk ]
    (∃ e1 ∈ sQueued.pendingList, e1.gen = 1 ∧ e1.bytes = 1024 ∧ e1.conflictCopyOnly = true) ∧
    (∃ e2 ∈ sQueued.pendingList, e2.gen = 2 ∧ e2.bytes = 2048 ∧ e2.conflictCopyOnly = false) ∧
    .rootConflictRescue 1 ∈ sDrained.commits ∧
    .primaryOriginalParent 2 ∈ sDrained.commits := by
  decide

/-- Per-generation conservation predicate: EVERY accepted edit `(g, b)` is accounted for. -/
def AllAcceptedConserved (s : MultiGenState) : Prop :=
  ∀ g b, (g, b) ∈ s.acceptedGens →
    (∃ c ∈ s.commits, c.gen = g) ∨
    (∃ e ∈ s.pendingList, e.gen = g ∧ e.bytes = b) ∨
    (g ∈ s.evictedGens ∧ s.userAlerted = true)

structure MultiGenInvariant (s : MultiGenState) : Prop where
  noReplacedParentCommits : ∀ g, .replacedParentF2 g ∉ s.commits
  replacedParentQueueTag  : s.parentState = .replacedByOtherFolder →
                              ∀ e ∈ s.pendingList, e.lastError = .parentReplaced
  allAcceptedConserved    : AllAcceptedConserved s

private theorem initialMultiGenState_invariant : MultiGenInvariant initialMultiGenState := by
  refine ⟨?_, ?_, ?_⟩
  · intro g h; simp [initialMultiGenState] at h
  · intro hp; simp [initialMultiGenState] at hp
  · intro g b h; simp [initialMultiGenState] at h

private theorem stepMultiGen_preserves_invariant (s : MultiGenState) (op : MultiGenOp)
    (inv : MultiGenInvariant s) : MultiGenInvariant (stepMultiGen s op) := by
  cases op with
  | acceptEditAndQueueTransient bytes =>
    by_cases hPos : bytes > 0
    · simp only [stepMultiGen, hPos, ↓reduceIte]
      refine ⟨inv.noReplacedParentCommits, ?_, ?_⟩
      · intro hp e he
        dsimp only at hp
        simp only [List.mem_cons, List.mem_map] at he
        rcases he with rfl | ⟨e0, he0, rfl⟩
        · simp [hp]
        · exact inv.replacedParentQueueTag hp e0 he0
      · intro g b hMem
        simp only [List.mem_cons] at hMem
        rcases hMem with hNew | hOld
        · injection hNew with hg hb
          subst hg; subst hb
          right; left
          exact ⟨_, List.mem_cons_self, rfl, rfl⟩
        · rcases inv.allAcceptedConserved g b hOld with hCom | ⟨e0, he0, hg0, hb0⟩ | hEv
          · left; exact hCom
          · right; left
            refine ⟨{ e0 with conflictCopyOnly := true }, ?_, hg0, hb0⟩
            exact List.mem_cons_of_mem _ (List.mem_map.mpr ⟨e0, he0, rfl⟩)
          · right; right; exact hEv
    · simpa [stepMultiGen, hPos] using inv
  | acceptEditAndQueueParentReplaced bytes =>
    by_cases hPos : bytes > 0
    · simp only [stepMultiGen, hPos, ↓reduceIte]
      refine ⟨inv.noReplacedParentCommits, ?_, ?_⟩
      · intro _ e he
        simp only [List.mem_cons, List.mem_map] at he
        rcases he with rfl | ⟨e0, _, rfl⟩ <;> rfl
      · intro g b hMem
        simp only [List.mem_cons] at hMem
        rcases hMem with hNew | hOld
        · injection hNew with hg hb
          subst hg; subst hb
          right; left
          exact ⟨_, List.mem_cons_self, rfl, rfl⟩
        · rcases inv.allAcceptedConserved g b hOld with hCom | ⟨e0, he0, hg0, hb0⟩ | hEv
          · left; exact hCom
          · right; left
            refine ⟨{ e0 with conflictCopyOnly := true, lastError := .parentReplaced }, ?_, hg0, hb0⟩
            exact List.mem_cons_of_mem _ (List.mem_map.mpr ⟨e0, he0, rfl⟩)
          · right; right; exact hEv
    · simp only [stepMultiGen, hPos, ↓reduceIte]
      refine ⟨inv.noReplacedParentCommits, ?_, ?_⟩
      · intro _ e he
        simp only [List.mem_map] at he
        rcases he with ⟨e0, _, rfl⟩
        rfl
      · intro g b hOld
        rcases inv.allAcceptedConserved g b hOld with hCom | ⟨e0, he0, hg0, hb0⟩ | hEv
        · left; exact hCom
        · right; left
          exact ⟨{ e0 with conflictCopyOnly := true, lastError := .parentReplaced },
            List.mem_map.mpr ⟨e0, he0, rfl⟩, hg0, hb0⟩
        · right; right; exact hEv
  | detectParentReplaced =>
    simp only [stepMultiGen]
    refine ⟨inv.noReplacedParentCommits, ?_, ?_⟩
    · intro _ e he
      simp only [List.mem_map] at he
      rcases he with ⟨e0, _, rfl⟩
      rfl
    · intro g b hOld
      rcases inv.allAcceptedConserved g b hOld with hCom | ⟨e0, he0, hg0, hb0⟩ | hEv
      · left; exact hCom
      · right; left
        exact ⟨{ e0 with lastError := .parentReplaced }, List.mem_map.mpr ⟨e0, he0, rfl⟩, hg0, hb0⟩
      · right; right; exact hEv
  | retryHeadOk =>
    cases hq : s.pendingList with
    | nil => simpa [stepMultiGen, hq] using inv
    | cons e rest =>
      simp only [stepMultiGen, hq]
      refine ⟨?_, ?_, ?_⟩
      · intro g' hMem
        simp only [List.mem_cons] at hMem
        rcases hMem with hHead | hTail
        · cases hcc : e.conflictCopyOnly with
          | true =>
            simp [multiGenCommitTarget, hcc] at hHead
          | false =>
            cases hp : s.parentState with
            | intact =>
              cases herr : e.lastError <;> simp [multiGenCommitTarget, hcc, bgRetryCommitTarget, hp, herr] at hHead
            | replacedByOtherFolder =>
              have hTag : e.lastError = .parentReplaced :=
                inv.replacedParentQueueTag hp e (by simp [hq])
              simp [multiGenCommitTarget, hcc, bgRetryCommitTarget, hp, hTag] at hHead
        · exact inv.noReplacedParentCommits g' hTail
      · intro hp e' he'
        exact inv.replacedParentQueueTag hp e' (by simp [hq, he'])
      · intro g b hOld
        rcases inv.allAcceptedConserved g b hOld with ⟨c, hc, hcg⟩ | ⟨e0, he0, hg0, hb0⟩ | hEv
        · left; exact ⟨c, List.mem_cons_of_mem _ hc, hcg⟩
        · rw [hq] at he0
          simp only [List.mem_cons] at he0
          rcases he0 with rfl | hRest
          · left
            exact ⟨multiGenCommitTarget s.parentState e0, List.mem_cons_self,
              by rw [multiGenCommitTarget_gen, hg0]⟩
          · right; left; exact ⟨e0, hRest, hg0, hb0⟩
        · right; right; exact hEv
  | retryHeadTransientFail =>
    cases hq : s.pendingList with
    | nil => simpa [stepMultiGen, hq] using inv
    | cons e rest =>
      simp only [stepMultiGen, hq]
      refine ⟨inv.noReplacedParentCommits, ?_, ?_⟩
      · intro hp e' he'
        simp only [List.mem_cons] at he'
        rcases he' with rfl | hRest
        · have hTag := inv.replacedParentQueueTag hp e (by simp [hq])
          simp [hTag, updateSavedErrorSticky]
        · exact inv.replacedParentQueueTag hp e' (by simp [hq, hRest])
      · intro g b hOld
        rcases inv.allAcceptedConserved g b hOld with hCom | ⟨e0, he0, hg0, hb0⟩ | hEv
        · left; exact hCom
        · rw [hq] at he0
          simp only [List.mem_cons] at he0
          rcases he0 with rfl | hRest
          · right; left; exact ⟨_, List.mem_cons_self, hg0, hb0⟩
          · right; left; exact ⟨e0, List.mem_cons_of_mem _ hRest, hg0, hb0⟩
        · right; right; exact hEv
  | retryHeadQuotaFail =>
    cases hq : s.pendingList with
    | nil => simpa [stepMultiGen, hq] using inv
    | cons e rest =>
      simp only [stepMultiGen, hq]
      refine ⟨inv.noReplacedParentCommits, ?_, ?_⟩
      · intro hp e' he'
        simp only [List.mem_cons] at he'
        rcases he' with rfl | hRest
        · have hTag := inv.replacedParentQueueTag hp e (by simp [hq])
          simp [hTag, updateSavedErrorSticky]
        · exact inv.replacedParentQueueTag hp e' (by simp [hq, hRest])
      · intro g b hOld
        rcases inv.allAcceptedConserved g b hOld with hCom | ⟨e0, he0, hg0, hb0⟩ | hEv
        · left; exact hCom
        · rw [hq] at he0
          simp only [List.mem_cons] at he0
          rcases he0 with rfl | hRest
          · right; left; exact ⟨_, List.mem_cons_self, hg0, hb0⟩
          · right; left; exact ⟨e0, List.mem_cons_of_mem _ hRest, hg0, hb0⟩
        · right; right; exact hEv
  | evictHeadWithAlert =>
    cases hq : s.pendingList with
    | nil => simpa [stepMultiGen, hq] using inv
    | cons e rest =>
      simp only [stepMultiGen, hq]
      refine ⟨inv.noReplacedParentCommits, ?_, ?_⟩
      · intro hp e' he'
        exact inv.replacedParentQueueTag hp e' (by simp [hq, he'])
      · intro g b hOld
        rcases inv.allAcceptedConserved g b hOld with hCom | ⟨e0, he0, hg0, hb0⟩ | ⟨hEvMem, _⟩
        · left; exact hCom
        · rw [hq] at he0
          simp only [List.mem_cons] at he0
          rcases he0 with rfl | hRest
          · right; right; exact ⟨by simp [hg0], rfl⟩
          · right; left; exact ⟨e0, hRest, hg0, hb0⟩
        · right; right; exact ⟨List.mem_cons_of_mem _ hEvMem, rfl⟩

private theorem runMultiGen_preserves_invariant (ops : List MultiGenOp) :
    ∀ s, MultiGenInvariant s → MultiGenInvariant (runMultiGen s ops) := by
  induction ops with
  | nil => intro s inv; exact inv
  | cons op rest ih =>
    intro s inv
    exact ih (stepMultiGen s op) (stepMultiGen_preserves_invariant s op inv)

/-- **Multi-Generation Conservation Theorem (`multi_generation_pending_preserves_all_accepted_edits`)**:
    Across ALL arbitrary sequences `ops : List MultiGenOp`, EVERY accepted generation `(g, b)`
    (both earlier pending generations demoted to `conflictCopyOnly` and the latest generation)
    is strictly conserved (committed/rescued, held intact in `pendingList`, or explicitly evicted
    with `userAlerted = true`), and zero commits ever target `.replacedParentF2`. -/
theorem multi_generation_pending_preserves_all_accepted_edits (ops : List MultiGenOp) :
    let s := runMultiGen initialMultiGenState ops
    AllAcceptedConserved s ∧ (∀ g, .replacedParentF2 g ∉ s.commits) :=
  let inv := runMultiGen_preserves_invariant ops initialMultiGenState initialMultiGenState_invariant
  ⟨inv.allAcceptedConserved, inv.noReplacedParentCommits⟩

end AiFactory.Formal.DokanSafetyContract
