/-!
# ResumableUploadAndSessionSafety — Upload Stream, Step Machine, Growth Detection, 2-Phase Intent Log, ActivityLog & LocalCleanup

Formally proves 4 critical communication / lifecycle / concurrency / OS-boundary contracts 1:1 with C#:

1. **Resumable `ChunkedUploadStream` & `DriveApi.PutChunkAsync` / `ReadCoreAsync` (`DriveApi.cs:502-552, 805-875`)**:
   - `position_conservation`: `sent + filled = totalWritten` across arbitrary write/flush sequences.
   - Non-trivial `PutChunkAsync` step machine (`PutChunkState`, `ServerChunkReply`, `stepPutChunk`, `runPutChunk`):
     * `putChunk_slice_always_in_bounds`: retry slice `skip = received - offset` is ALWAYS `0 ≤ skip ≤ chunkLen`.
     * `putChunk_measure_strictly_decreases`: lexicographic measure `(endPos - offset, maxAttempts - attempt)` strictly
       decreases on EVERY `.cont` transition (zero infinite retry loops!).
     * `buggy_final_zero_chunk_308_aborts` vs `fixed_putChunk_final_never_returns_none`:
       for ANY reply trace `replies`, a final chunk (`isFinal = true`) NEVER returns `.resumeNeedMore`.
   - Real buffer/offset `ReadCoreAsync` growth detection:
     * `buggy_readCore_misses_unprobed_oversized_200`: checking only `probe && total > destLen` misses growth on
       an oversized `200 OK` read (`destLen > expectedSize - offset`).
     * `readCore_detects_growth_at_or_past_eof`: checking `offset + total > expectedSize` detects 100% of file
       growth whenever `offset ≤ expectedSize`, `offset + destLen ≥ expectedSize`, and `actualSize > expectedSize`.

2. **`GoogleAccountSession` Generation & `GoogleAccountStore.RecoverPendingCommit` (`GoogleAccounts.cs:465-535`)**:
   - Exact 5-state `GoogleAccountState` enum (bound 1:1 to C# via `bindings.json`).
   - `buggy_advance_gen_leaks_old_refresh` vs `fixed_inFlight_refresh_matches_generation`.
   - Exact 1:1 `ClientCommitPlan` intent-log model (`oldClient`, `newClientHash`, `beforeGrant`, `afterGrant`):
     * `recoverPendingCommit_4_cutpoints_atomic_and_idempotent`: all 4 normal crash cut points settle uniquely
       and idempotently to either `(oldClient, beforeGrant)` or `(some newClientHash, some afterGrant)`.
     * `recoverPendingCommit_tampered_fail_closed`: any external client/grant tampering fails closed with `.failClosedError`.

3. **`ActivityLog` × `NativeUnlock.Lock` Linearization (`ActivityFeed.cs`)**:
   - `buggy_unlocked_accepts_leaks_filename` vs `fixed_locked_accepts_zero_post_lock_leak`.

4. **`LocalCleanup.Verified` Partial-Hydration Safety (`LocalCleanup.cs`)**:
   - `buggy_probe_allows_unsynced_partial_delete` vs `fixed_cleanup_never_deletes_unsynced`.
-/

namespace AiFactory.Formal.ResumableUploadAndSessionSafety

/-! ## Section 1A: `ChunkedUploadStream` Position Conservation -/

structure UploadStreamState where
  chunkSize    : Nat
  sent         : Nat
  filled       : Nat
  totalWritten : Nat
  deriving DecidableEq, Repr

inductive UploadStreamOp where
  | writeBytes (n : Nat)
  | flushChunk
  deriving DecidableEq, Repr

def initUploadStream (chunkSize : Nat) : UploadStreamState :=
  { chunkSize := max 1 chunkSize, sent := 0, filled := 0, totalWritten := 0 }

def stepUploadStream (s : UploadStreamState) (op : UploadStreamOp) : UploadStreamState :=
  match op with
  | .writeBytes n =>
      let cap := max 1 s.chunkSize
      let room := cap - s.filled
      let take := min n room
      { s with filled := s.filled + take, totalWritten := s.totalWritten + take }
  | .flushChunk =>
      { s with sent := s.sent + s.filled, filled := 0 }

def runUploadStream (s : UploadStreamState) (ops : List UploadStreamOp) : UploadStreamState :=
  ops.foldl stepUploadStream s

/-- **Position Conservation Law (`sent + filled = totalWritten`)**:
    Across ANY interleaved sequence of writes and chunk flushes, `sent + filled` is invariant. -/
theorem position_conservation (chunkSize : Nat) (ops : List UploadStreamOp) :
    let st := runUploadStream (initUploadStream chunkSize) ops
    st.sent + st.filled = st.totalWritten := by
  have hStep : ∀ (s : UploadStreamState) (op : UploadStreamOp),
      s.sent + s.filled = s.totalWritten →
      (stepUploadStream s op).sent + (stepUploadStream s op).filled = (stepUploadStream s op).totalWritten := by
    intro s op hInv
    cases op with
    | writeBytes n => simp [stepUploadStream]; omega
    | flushChunk   => simp [stepUploadStream]; omega
  have hRun : ∀ (os : List UploadStreamOp) (s : UploadStreamState),
      s.sent + s.filled = s.totalWritten →
      (runUploadStream s os).sent + (runUploadStream s os).filled = (runUploadStream s os).totalWritten := by
    intro os
    induction os with
    | nil => intro s h; exact h
    | cons op rest ih =>
      intro s h
      exact ih (stepUploadStream s op) (hStep s op h)
  exact hRun ops (initUploadStream chunkSize) rfl

/-! ## Section 1B: `DriveApi.PutChunkAsync` Non-Trivial Step Machine (`DriveApi.cs:805-875`) -/

def maxPutChunkAttempts : Nat := 6

/-- Exact state of `DriveApi.PutChunkAsync` loop (`offset`, `chunk.Length`, `total`, `attempt`). -/
structure PutChunkState where
  offset   : Nat
  chunkLen : Nat
  total    : Option Nat
  attempt  : Nat
  deriving DecidableEq, Repr

def PutChunkState.endPos (s : PutChunkState) : Nat :=
  s.offset + s.chunkLen

def PutChunkState.isFinal (s : PutChunkState) : Bool :=
  s.total == some s.endPos

/-- Exact server reply cases encountered inside `DriveApi.PutChunkAsync`. -/
inductive ServerChunkReply where
  | http200 (itemId : Nat)
  | http308 (received : Nat)
  | transientFail (resumeDone : Option Nat) (resumeReceived : Nat)
  deriving DecidableEq, Repr

/-- Terminal outcome of `PutChunkAsync`. -/
inductive PutChunkOutcome where
  | completedItem (itemId : Nat)
  | resumeNeedMore
  | protocolAbort
  deriving DecidableEq, Repr

/-- Single loop iteration result: either terminal `.done` or `.cont nextState sliceSkip`. -/
inductive PutChunkStepResult where
  | done (outcome : PutChunkOutcome)
  | cont (next : PutChunkState) (sliceSkip : Nat)
  deriving DecidableEq, Repr

/-- Exact 1:1 step function of `DriveApi.PutChunkAsync` (`DriveApi.cs:805-875`). -/
def stepPutChunk (s : PutChunkState) (reply : ServerChunkReply) : PutChunkStepResult :=
  let endP := s.endPos
  let isFin := s.isFinal
  match reply with
  | .http200 itemId =>
      .done (.completedItem itemId)
  | .http308 received =>
      if !isFin && received ≥ endP then
        .done .resumeNeedMore
      else if received < s.offset then
        .done .protocolAbort
      else if received ≥ endP || received == s.offset then
        if s.attempt ≥ maxPutChunkAttempts then
          .done .protocolAbort
        else if received ≥ endP && s.chunkLen > 0 then
          .cont { s with offset := endP, chunkLen := 0, attempt := s.attempt + 1 } s.chunkLen
        else
          .cont { s with attempt := s.attempt + 1 } 0
      else
        let skip := received - s.offset
        .cont { s with offset := received, chunkLen := s.chunkLen - skip } skip
  | .transientFail resumeDone resumeReceived =>
      if s.attempt ≥ maxPutChunkAttempts then
        .done .protocolAbort
      else
        match resumeDone with
        | some id => .done (.completedItem id)
        | none =>
            if !isFin && resumeReceived ≥ endP then
              .done .resumeNeedMore
            else if resumeReceived < s.offset then
              .done .protocolAbort
            else if resumeReceived ≥ endP then
              .cont { s with offset := endP, chunkLen := 0, attempt := s.attempt + 1 } s.chunkLen
            else
              let skip := resumeReceived - s.offset
              .cont { s with offset := resumeReceived, chunkLen := s.chunkLen - skip, attempt := s.attempt + 1 } skip

/-- Finite-fuel execution of `stepPutChunk` over an arbitrary list of server replies. -/
def runPutChunk : PutChunkState → List ServerChunkReply → PutChunkOutcome
  | _, [] => .protocolAbort
  | s, r :: rs =>
      match stepPutChunk s r with
      | .done out   => out
      | .cont s' _  => runPutChunk s' rs

/-- Buggy `PutChunkAsync` (pre-fix): omitted `!isFinal` guard on `received >= end`, so a 0-byte
    final chunk (`offset = 0, chunkLen = 0, total = some 0`) receiving `308 (Range: none -> 0)`
    evaluated `0 >= 0` as "chunk already received" and returned `none` (`resumeNeedMore`)! -/
def putChunk308Buggy (isFinal : Bool) (offset len serverReceived : Nat) : PutChunkOutcome :=
  let _ := isFinal
  if serverReceived ≥ offset + len then .resumeNeedMore
  else .protocolAbort

theorem buggy_final_zero_chunk_308_aborts :
    putChunk308Buggy true 0 0 0 = .resumeNeedMore := rfl

/-- **Theorem 1 (Slice Boundary Safety & End-Position Conservation)**:
    On EVERY `.cont s' skip` transition of `stepPutChunk`, the slice amount `skip` stays strictly
    within `0 ≤ skip ≤ s.chunkLen` (zero `ArgumentOutOfRangeException`), and `endPos`, `total`,
    and `isFinal` are invariant! -/
theorem putChunk_slice_always_in_bounds (s s' : PutChunkState) (reply : ServerChunkReply) (skip : Nat)
    (hStep : stepPutChunk s reply = .cont s' skip) :
    skip ≤ s.chunkLen ∧
    s'.endPos = s.endPos ∧
    s'.total = s.total ∧
    s'.isFinal = s.isFinal := by
  unfold stepPutChunk at hStep
  cases reply with
  | http200 itemId =>
    simp at hStep
  | http308 received =>
    dsimp only at hStep
    by_cases h1 : (!s.isFinal && decide (received ≥ s.endPos)) = true
    · simp [h1] at hStep
    · simp only [h1, Bool.false_eq_true, ↓reduceIte] at hStep
      by_cases h2 : received < s.offset
      · simp [h2] at hStep
      · simp only [h2, ↓reduceIte] at hStep
        by_cases h3 : (decide (received ≥ s.endPos) || (received == s.offset)) = true
        · simp only [h3, ↓reduceIte] at hStep
          by_cases h4 : s.attempt ≥ maxPutChunkAttempts
          · simp [h4] at hStep
          · simp only [h4, ↓reduceIte] at hStep
            by_cases h5 : (decide (received ≥ s.endPos) && decide (s.chunkLen > 0)) = true
            · simp only [h5, ↓reduceIte, PutChunkStepResult.cont.injEq] at hStep
              rcases hStep with ⟨rfl, rfl⟩
              refine ⟨Nat.le_refl _, ?_, rfl, ?_⟩
              · simp [PutChunkState.endPos]
              · simp [PutChunkState.isFinal, PutChunkState.endPos]
            · simp only [h5, Bool.false_eq_true, ↓reduceIte, PutChunkStepResult.cont.injEq] at hStep
              rcases hStep with ⟨rfl, rfl⟩
              refine ⟨Nat.zero_le _, rfl, rfl, rfl⟩
        · simp only [h3, Bool.false_eq_true, ↓reduceIte, PutChunkStepResult.cont.injEq] at hStep
          rcases hStep with ⟨rfl, rfl⟩
          have hNotGe : ¬ (received ≥ s.endPos) := by
            intro hGe
            have : (decide (received ≥ s.endPos) || (received == s.offset)) = true := by simp [hGe]
            exact h3 this
          have hEnd : s.endPos = s.offset + s.chunkLen := rfl
          refine ⟨by omega, ?_, rfl, ?_⟩
          · unfold PutChunkState.endPos; dsimp only; omega
          · unfold PutChunkState.isFinal PutChunkState.endPos; dsimp only
            have : received + (s.chunkLen - (received - s.offset)) = s.offset + s.chunkLen := by omega
            rw [this]
  | transientFail resumeDone resumeReceived =>
    dsimp only at hStep
    by_cases hAtt : s.attempt ≥ maxPutChunkAttempts
    · simp [hAtt] at hStep
    · simp only [hAtt, ↓reduceIte] at hStep
      cases resumeDone with
      | some id => simp at hStep
      | none =>
        dsimp only at hStep
        by_cases h1 : (!s.isFinal && decide (resumeReceived ≥ s.endPos)) = true
        · simp [h1] at hStep
        · simp only [h1, Bool.false_eq_true, ↓reduceIte] at hStep
          by_cases h2 : resumeReceived < s.offset
          · simp [h2] at hStep
          · simp only [h2, ↓reduceIte] at hStep
            by_cases h3 : resumeReceived ≥ s.endPos
            · simp only [h3, ↓reduceIte, PutChunkStepResult.cont.injEq] at hStep
              rcases hStep with ⟨rfl, rfl⟩
              refine ⟨Nat.le_refl _, ?_, rfl, ?_⟩
              · simp [PutChunkState.endPos]
              · simp [PutChunkState.isFinal, PutChunkState.endPos]
            · simp only [h3, ↓reduceIte, PutChunkStepResult.cont.injEq] at hStep
              rcases hStep with ⟨rfl, rfl⟩
              have hEnd : s.endPos = s.offset + s.chunkLen := rfl
              refine ⟨by omega, ?_, rfl, ?_⟩
              · unfold PutChunkState.endPos; dsimp only; omega
              · unfold PutChunkState.isFinal PutChunkState.endPos; dsimp only
                have : resumeReceived + (s.chunkLen - (resumeReceived - s.offset)) = s.offset + s.chunkLen := by omega
                rw [this]

/-- **Theorem 2 (Strict Lexicographic Termination Measure Decrease — Zero Infinite Retries)**:
    On EVERY `.cont s' skip` transition of `stepPutChunk`, the pair
    `(endPos - offset, maxPutChunkAttempts - attempt)` strictly decreases in lexicographic order! -/
theorem putChunk_measure_strictly_decreases (s s' : PutChunkState) (reply : ServerChunkReply) (skip : Nat)
    (hStep : stepPutChunk s reply = .cont s' skip) :
    (s'.endPos - s'.offset < s.endPos - s.offset) ∨
    (s'.endPos - s'.offset = s.endPos - s.offset ∧
     maxPutChunkAttempts - s'.attempt < maxPutChunkAttempts - s.attempt) := by
  unfold stepPutChunk at hStep
  cases reply with
  | http200 itemId => simp at hStep
  | http308 received =>
    dsimp only at hStep
    by_cases h1 : (!s.isFinal && decide (received ≥ s.endPos)) = true
    · simp [h1] at hStep
    · simp only [h1, Bool.false_eq_true, ↓reduceIte] at hStep
      by_cases h2 : received < s.offset
      · simp [h2] at hStep
      · simp only [h2, ↓reduceIte] at hStep
        by_cases h3 : (decide (received ≥ s.endPos) || (received == s.offset)) = true
        · simp only [h3, ↓reduceIte] at hStep
          by_cases h4 : s.attempt ≥ maxPutChunkAttempts
          · simp [h4] at hStep
          · simp only [h4, ↓reduceIte] at hStep
            by_cases h5 : (decide (received ≥ s.endPos) && decide (s.chunkLen > 0)) = true
            · simp only [h5, ↓reduceIte, PutChunkStepResult.cont.injEq] at hStep
              rcases hStep with ⟨rfl, rfl⟩
              have hPos : s.chunkLen > 0 := by
                simp only [Bool.and_eq_true, decide_eq_true_eq] at h5
                exact h5.2
              left
              unfold PutChunkState.endPos; dsimp only; omega
            · simp only [h5, Bool.false_eq_true, ↓reduceIte, PutChunkStepResult.cont.injEq] at hStep
              rcases hStep with ⟨rfl, rfl⟩
              right
              unfold PutChunkState.endPos; dsimp only; omega
        · simp only [h3, Bool.false_eq_true, ↓reduceIte, PutChunkStepResult.cont.injEq] at hStep
          rcases hStep with ⟨rfl, rfl⟩
          have hNotGe : ¬ (received ≥ s.endPos) := by
            intro hGe
            have : (decide (received ≥ s.endPos) || (received == s.offset)) = true := by simp [hGe]
            exact h3 this
          have hNeOff : received ≠ s.offset := by
            intro hEq
            have : (decide (received ≥ s.endPos) || (received == s.offset)) = true := by simp [hEq]
            exact h3 this
          left
          unfold PutChunkState.endPos at hNotGe ⊢; dsimp only; omega
  | transientFail resumeDone resumeReceived =>
    dsimp only at hStep
    by_cases hAtt : s.attempt ≥ maxPutChunkAttempts
    · simp [hAtt] at hStep
    · simp only [hAtt, ↓reduceIte] at hStep
      cases resumeDone with
      | some id => simp at hStep
      | none =>
        dsimp only at hStep
        by_cases h1 : (!s.isFinal && decide (resumeReceived ≥ s.endPos)) = true
        · simp [h1] at hStep
        · simp only [h1, Bool.false_eq_true, ↓reduceIte] at hStep
          by_cases h2 : resumeReceived < s.offset
          · simp [h2] at hStep
          · simp only [h2, ↓reduceIte] at hStep
            by_cases h3 : resumeReceived ≥ s.endPos
            · simp only [h3, ↓reduceIte, PutChunkStepResult.cont.injEq] at hStep
              rcases hStep with ⟨rfl, rfl⟩
              by_cases hPos : s.chunkLen > 0
              · left; unfold PutChunkState.endPos; dsimp only; omega
              · right; unfold PutChunkState.endPos; dsimp only; omega
            · simp only [h3, ↓reduceIte, PutChunkStepResult.cont.injEq] at hStep
              rcases hStep with ⟨rfl, rfl⟩
              by_cases hGt : resumeReceived > s.offset
              · left; unfold PutChunkState.endPos at h3 ⊢; dsimp only; omega
              · right; unfold PutChunkState.endPos at h3 ⊢; dsimp only; omega

private theorem stepPutChunk_final_never_done_resumeNeedMore (s : PutChunkState)
    (reply : ServerChunkReply) (hFin : s.isFinal = true) :
    stepPutChunk s reply ≠ .done .resumeNeedMore := by
  unfold stepPutChunk
  cases reply with
  | http200 itemId => simp
  | http308 received =>
    simp only [hFin, Bool.not_true, Bool.false_and, Bool.false_eq_true, ↓reduceIte]
    split <;> try simp
    split <;> try simp
    split <;> try simp
    split <;> simp
  | transientFail resumeDone resumeReceived =>
    simp only [hFin, Bool.not_true, Bool.false_and, Bool.false_eq_true, ↓reduceIte]
    split
    · simp
    · cases resumeDone with
      | some _ => simp
      | none =>
        split
        · simp
        · split
          · simp
          · split <;> simp

/-- **Theorem 3 (Final Chunk Never Returns `none` / `.resumeNeedMore`)**:
    For ANY `PutChunkState` with `isFinal = true` and ANY arbitrary list of server replies,
    `runPutChunk` NEVER mis-terminates with `.resumeNeedMore` — it returns strictly
    `.completedItem id` or explicit `.protocolAbort`! -/
theorem fixed_putChunk_final_never_returns_none
    (s : PutChunkState) (replies : List ServerChunkReply)
    (hFin : s.isFinal = true) :
    runPutChunk s replies ≠ .resumeNeedMore := by
  induction replies generalizing s with
  | nil => simp [runPutChunk]
  | cons r rs ih =>
    unfold runPutChunk
    cases hStep : stepPutChunk s r with
    | done out =>
      intro hEq
      subst hEq
      exact stepPutChunk_final_never_done_resumeNeedMore s r hFin hStep
    | cont s' skip =>
      have hInv := putChunk_slice_always_in_bounds s s' r skip hStep
      exact ih s' (by rw [hInv.2.2.2, hFin])

/-! ## Section 1C: `ReadCoreAsync` Real Buffer/Offset Growth Detection (`DriveApi.cs:502-550`) -/

/-- Exact `ReadCoreAsync` read-length calculation for `(offset, destLen, expectedSize, actualSize)`.
    Models `probe := decide (offset + destLen == expectedSize)`, request cap
    `ask := destLen + (if probe then 1 else 0)`, and bytes returned `total := min ask (actualSize - offset)`. -/
def readCoreProbe (offset destLen expectedSize : Nat) : Bool :=
  decide (offset + destLen == expectedSize)

def readCoreAsk (offset destLen expectedSize : Nat) : Nat :=
  destLen + if readCoreProbe offset destLen expectedSize then 1 else 0

def readCoreActualTotal (offset destLen expectedSize actualSize : Nat) : Nat :=
  min (readCoreAsk offset destLen expectedSize) (actualSize - offset)

/-- Legacy buggy growth check: only checked the 1-byte probe (`probe && total > destLen`),
    missing file growth when `destLen > expectedSize - offset` (e.g., an oversized `200 OK`
    buffer read returns `actualSize > expectedSize` bytes directly without `probe = true`!). -/
def readCoreGrowthBuggy (offset destLen expectedSize actualSize : Nat) : Bool :=
  let probe := readCoreProbe offset destLen expectedSize
  let total := readCoreActualTotal offset destLen expectedSize actualSize
  probe && decide (total > destLen)

/-- Fixed growth check (`DriveApi.cs:535-539`): checks `offset + total > expectedSize`. -/
def readCoreGrowthFixed (offset destLen expectedSize actualSize : Nat) : Bool :=
  let total := readCoreActualTotal offset destLen expectedSize actualSize
  decide (offset + total > expectedSize)

/-- **Counterexample (`buggy_readCore_misses_unprobed_oversized_200`)**:
    When `offset = 0`, `expectedSize = 100`, `destLen = 200`, and the remote file grew to
    `actualSize = 150` (returned in a `200 OK` response), `probe` is `false` so
    `readCoreGrowthBuggy` misses the growth, whereas `readCoreGrowthFixed` detects it! -/
theorem buggy_readCore_misses_unprobed_oversized_200 :
    readCoreGrowthBuggy 0 200 100 150 = false ∧
    readCoreGrowthFixed 0 200 100 150 = true := by
  decide

/-- **Total Growth Detection Theorem (`readCore_detects_growth_at_or_past_eof`)**:
    Whenever `offset ≤ expectedSize`, the read reaches or passes `expectedSize`
    (`offset + destLen ≥ expectedSize`), and the remote file grew (`actualSize > expectedSize`),
    `offset + total > expectedSize` ALWAYS holds (100% detection!). -/
theorem readCore_detects_growth_at_or_past_eof
    (offset destLen expectedSize actualSize : Nat)
    (hOff : offset ≤ expectedSize)
    (hReach : offset + destLen ≥ expectedSize)
    (hGrew : actualSize > expectedSize) :
    readCoreGrowthFixed offset destLen expectedSize actualSize = true := by
  unfold readCoreGrowthFixed readCoreActualTotal readCoreAsk readCoreProbe
  simp only [decide_eq_true_eq]
  by_cases hEq : offset + destLen = expectedSize
  · simp only [hEq, beq_self_eq_true, ↓reduceIte]
    omega
  · have hBeq : (offset + destLen == expectedSize) = false := beq_false_of_ne hEq
    simp only [hBeq, Bool.false_eq_true, ↓reduceIte, Nat.add_zero]
    omega

/-! ## Section 2A: `GoogleAccountSession` Generation & In-Flight Refresh -/

/-- Exact 5-state enum matching C# `CryptDrive.Google.GoogleAccountState` (bound in `bindings.json`). -/
inductive GoogleAccountState where
  | unread
  | active
  | needsReauth
  | signingOut
  | removed
  deriving DecidableEq, Repr

/-- Session state modeling `_generation` and an optional in-flight token refresh tagged with
    the generation `refreshGen` that started it. -/
structure AccountSessionState where
  state           : GoogleAccountState
  generation      : Nat
  inFlightRefresh : Option Nat
  deriving DecidableEq, Repr

inductive SessionOp where
  | startRefresh
  | finishRefresh (forGen : Nat)
  | advanceGeneration (nextState : GoogleAccountState)
  deriving DecidableEq, Repr

def initialAccountSession : AccountSessionState :=
  { state := .active, generation := 1, inFlightRefresh := none }

/-- Buggy `AdvanceGeneration`: increments `generation` without clearing `inFlightRefresh`! -/
def stepSessionBuggy (s : AccountSessionState) (op : SessionOp) : AccountSessionState :=
  match op with
  | .startRefresh =>
      match s.inFlightRefresh with
      | some _ => s
      | none   => { s with inFlightRefresh := some s.generation }
  | .finishRefresh g =>
      if s.inFlightRefresh == some g then { s with inFlightRefresh := none } else s
  | .advanceGeneration st =>
      { s with state := st, generation := s.generation + 1 }

/-- Fixed `AdvanceGeneration`: atomically clears `inFlightRefresh := none` whenever generation advances. -/
def stepSessionFixed (s : AccountSessionState) (op : SessionOp) : AccountSessionState :=
  match op with
  | .startRefresh =>
      match s.inFlightRefresh with
      | some _ => s
      | none   => { s with inFlightRefresh := some s.generation }
  | .finishRefresh g =>
      if s.inFlightRefresh == some g then { s with inFlightRefresh := none } else s
  | .advanceGeneration st =>
      { state := st, generation := s.generation + 1, inFlightRefresh := none }

def runSessionFixed (s : AccountSessionState) (ops : List SessionOp) : AccountSessionState :=
  ops.foldl stepSessionFixed s

theorem buggy_advance_gen_leaks_old_refresh :
    let s1 := stepSessionBuggy initialAccountSession .startRefresh
    let s2 := stepSessionBuggy s1 (.advanceGeneration .needsReauth)
    s2.generation = 2 ∧ s2.inFlightRefresh = some 1 := by
  decide

theorem fixed_inFlight_refresh_matches_generation (ops : List SessionOp) :
    let st := runSessionFixed initialAccountSession ops
    ∀ g, st.inFlightRefresh = some g → g = st.generation := by
  have hStep : ∀ (s : AccountSessionState) (op : SessionOp),
      (∀ g, s.inFlightRefresh = some g → g = s.generation) →
      ∀ g, (stepSessionFixed s op).inFlightRefresh = some g → g = (stepSessionFixed s op).generation := by
    intro s op hInv g hg
    cases op with
    | startRefresh =>
      cases hCur : s.inFlightRefresh with
      | some g0 =>
        simp only [stepSessionFixed, hCur] at hg ⊢
        rw [Option.some.inj hg] at hCur
        exact hInv g hCur
      | none =>
        simp only [stepSessionFixed, hCur] at hg ⊢
        exact (Option.some.inj hg).symm
    | finishRefresh g0 =>
      by_cases hEq : (s.inFlightRefresh == some g0) = true
      · simp [stepSessionFixed, hEq] at hg
      · have hEqF : (s.inFlightRefresh == some g0) = false := by
          cases h : (s.inFlightRefresh == some g0) with
          | false => rfl
          | true => exact absurd h hEq
        simp only [stepSessionFixed, hEqF, Bool.false_eq_true, ↓reduceIte] at hg ⊢
        exact hInv g hg
    | advanceGeneration st =>
      simp [stepSessionFixed] at hg
  have hRun : ∀ (os : List SessionOp) (s : AccountSessionState),
      (∀ g, s.inFlightRefresh = some g → g = s.generation) →
      ∀ g, (runSessionFixed s os).inFlightRefresh = some g → g = (runSessionFixed s os).generation := by
    intro os
    induction os with
    | nil => intro s h; exact h
    | cons op rest ih =>
      intro s h
      exact ih (stepSessionFixed s op) (hStep s op h)
  exact hRun ops initialAccountSession (by intro g hg; simp [initialAccountSession] at hg)

/-! ## Section 2B: `GoogleAccountStore.RecoverPendingCommit` 1:1 Intent-Log Model (`GoogleAccounts.cs:465-535`) -/

/-- Exact 1:1 model of C# `ClientCommit` intent log persisted before promoting `google-client.pending.json`. -/
structure ClientCommitPlan where
  oldClient     : Option Nat
  newClientHash : Nat
  beforeGrant   : Option Nat
  afterGrant    : Nat
  deriving DecidableEq, Repr

/-- Exact on-disk state inspected by `GoogleAccountStore.RecoverPendingCommit`. -/
structure CommitDiskState where
  plan        : Option ClientCommitPlan
  liveClient  : Option Nat
  recordGrant : Option Nat
  deriving DecidableEq, Repr

/-- Result of `RecoverPendingCommit`: either reconciled clean state or explicit `.failClosedError` (`IOException`). -/
inductive RecoverResult where
  | ok (disk : CommitDiskState)
  | failClosedError
  deriving DecidableEq, Repr

/-- Exact 1:1 model of `GoogleAccountStore.RecoverPendingCommit` (`GoogleAccounts.cs:465-483`):
    - If `plan = none`: no-op.
    - If `recordGrant == some plan.afterGrant && liveClient == some plan.newClientHash`:
      both sides committed -> delete intent plan.
    - Else if `recordGrant != plan.beforeGrant`: external/unreconcilable grant -> `.failClosedError`.
    - Else if `liveClient != some plan.newClientHash && liveClient != plan.oldClient`:
      external client modification while pending -> `.failClosedError`.
    - Else: restore `liveClient := plan.oldClient` and delete intent plan. -/
def recoverPendingCommit (d : CommitDiskState) : RecoverResult :=
  match d.plan with
  | none => .ok d
  | some plan =>
      let isNewClient := d.liveClient == some plan.newClientHash
      if d.recordGrant == some plan.afterGrant && isNewClient then
        .ok { d with plan := none }
      else if d.recordGrant != plan.beforeGrant then
        .failClosedError
      else
        let isOldClient := d.liveClient == plan.oldClient
        if !isNewClient && !isOldClient then
          .failClosedError
        else
          .ok { plan := none, liveClient := plan.oldClient, recordGrant := d.recordGrant }

/-- Exact 4 normal crash cut points of `CommitPendingClientAndGrant` (`GoogleAccounts.cs:491-535`). -/
inductive CommitCrashPoint where
  | beforePlan
  | afterPlanBeforeMove
  | afterMoveBeforeGrant
  | afterGrantBeforeCleanup
  deriving DecidableEq, Repr

def diskAtCommitCrash (oldClient : Option Nat) (newClientHash : Nat)
    (beforeGrant : Option Nat) (afterGrant : Nat) : CommitCrashPoint → CommitDiskState
  | .beforePlan =>
      { plan := none
        liveClient := oldClient
        recordGrant := beforeGrant }
  | .afterPlanBeforeMove =>
      { plan := some { oldClient, newClientHash, beforeGrant, afterGrant }
        liveClient := oldClient
        recordGrant := beforeGrant }
  | .afterMoveBeforeGrant =>
      { plan := some { oldClient, newClientHash, beforeGrant, afterGrant }
        liveClient := some newClientHash
        recordGrant := beforeGrant }
  | .afterGrantBeforeCleanup =>
      { plan := some { oldClient, newClientHash, beforeGrant, afterGrant }
        liveClient := some newClientHash
        recordGrant := some afterGrant }

/-- **4-Cut-Point Atomic & Idempotent Recovery Theorem (`recoverPendingCommit_4_cutpoints_atomic_and_idempotent`)**:
    Across ALL 4 normal crash cut points of `CommitPendingClientAndGrant` (with distinct
    `beforeGrant ≠ some afterGrant` guaranteed by monotonic `Rev + 1`), `recoverPendingCommit`
    NEVER fails, removes the intent plan, converges uniquely to either `(oldClient, beforeGrant)`
    or `(some newClientHash, some afterGrant)`, and is strictly idempotent! -/
theorem recoverPendingCommit_4_cutpoints_atomic_and_idempotent
    (oldClient : Option Nat) (newClientHash : Nat)
    (beforeGrant : Option Nat) (afterGrant : Nat)
    (hDistinctGrant : beforeGrant ≠ some afterGrant)
    (cp : CommitCrashPoint) :
    ∃ d' : CommitDiskState,
      recoverPendingCommit (diskAtCommitCrash oldClient newClientHash beforeGrant afterGrant cp) = .ok d' ∧
      d'.plan = none ∧
      ((d'.liveClient = oldClient ∧ d'.recordGrant = beforeGrant) ∨
       (d'.liveClient = some newClientHash ∧ d'.recordGrant = some afterGrant)) ∧
      recoverPendingCommit d' = .ok d' := by
  have hGrantNe : (beforeGrant == some afterGrant) = false := beq_false_of_ne hDistinctGrant
  cases cp with
  | beforePlan =>
    refine ⟨{ plan := none, liveClient := oldClient, recordGrant := beforeGrant }, ?_, rfl, Or.inl ⟨rfl, rfl⟩, rfl⟩
    rfl
  | afterPlanBeforeMove =>
    refine ⟨{ plan := none, liveClient := oldClient, recordGrant := beforeGrant }, ?_, rfl, Or.inl ⟨rfl, rfl⟩, rfl⟩
    simp [diskAtCommitCrash, recoverPendingCommit, hGrantNe]
  | afterMoveBeforeGrant =>
    refine ⟨{ plan := none, liveClient := oldClient, recordGrant := beforeGrant }, ?_, rfl, Or.inl ⟨rfl, rfl⟩, rfl⟩
    simp [diskAtCommitCrash, recoverPendingCommit, hGrantNe]
  | afterGrantBeforeCleanup =>
    refine ⟨{ plan := none, liveClient := some newClientHash, recordGrant := some afterGrant }, ?_, rfl, Or.inr ⟨rfl, rfl⟩, rfl⟩
    simp [diskAtCommitCrash, recoverPendingCommit]

/-- **Fail-Closed Tampering Rejection Theorem (`recoverPendingCommit_tampered_fail_closed`)**:
    Whenever an intent `plan` is present and the disk exhibits external tampering or an
    inconsistent state (neither committed `(some newClientHash, some afterGrant)` nor
    rollback-eligible `(oldClient ∨ some newClientHash, beforeGrant)`), `recoverPendingCommit`
    strictly returns `.failClosedError` without guessing or silently overwriting! -/
theorem recoverPendingCommit_tampered_fail_closed
    (plan : ClientCommitPlan) (liveClient recordGrant : Option Nat)
    (hNotCommitted : ¬ (recordGrant = some plan.afterGrant ∧ liveClient = some plan.newClientHash))
    (hNotRollback : ¬ (recordGrant = plan.beforeGrant ∧
                        (liveClient = some plan.newClientHash ∨ liveClient = plan.oldClient))) :
    recoverPendingCommit { plan := some plan, liveClient, recordGrant } = .failClosedError := by
  unfold recoverPendingCommit
  dsimp only
  have hCommitFalse : (recordGrant == some plan.afterGrant && (liveClient == some plan.newClientHash)) = false := by
    cases h : (recordGrant == some plan.afterGrant && (liveClient == some plan.newClientHash)) with
    | false => rfl
    | true =>
      exfalso
      simp only [Bool.and_eq_true, beq_iff_eq] at h
      exact hNotCommitted h
  simp only [hCommitFalse, Bool.false_eq_true, ↓reduceIte]
  by_cases hGrantBefore : recordGrant = plan.beforeGrant
  · have hBneFalse : (recordGrant != plan.beforeGrant) = false := by simp [hGrantBefore]
    simp only [hBneFalse, Bool.false_eq_true, ↓reduceIte]
    have hNeither : liveClient ≠ some plan.newClientHash ∧ liveClient ≠ plan.oldClient := by
      constructor
      · intro hNew; exact hNotRollback ⟨hGrantBefore, Or.inl hNew⟩
      · intro hOld; exact hNotRollback ⟨hGrantBefore, Or.inr hOld⟩
    have hNewF : (liveClient == some plan.newClientHash) = false := beq_false_of_ne hNeither.1
    have hOldF : (liveClient == plan.oldClient) = false := beq_false_of_ne hNeither.2
    simp [hNewF, hOldF]
  · have hBneTrue : (recordGrant != plan.beforeGrant) = true := by
      simp [bne, beq_false_of_ne hGrantBefore]
    simp [hBneTrue]

/-! ## Section 3: `ActivityLog` × `NativeUnlock.Lock` Linearization -/

structure ActivityLockState where
  keyInMemory    : Bool
  logHasSecret   : Bool
  cachedAcceptOk : Bool
  deriving DecidableEq, Repr

inductive ActivityInterleaveOp where
  | checkAcceptsUnlocked
  | lockAndPurge
  | appendUsingCachedAccept
  | appendUnderLockCheckingAccepts
  deriving DecidableEq, Repr

def initActivityLock : ActivityLockState :=
  { keyInMemory := true, logHasSecret := false, cachedAcceptOk := false }

def stepActivity (s : ActivityLockState) (op : ActivityInterleaveOp) : ActivityLockState :=
  match op with
  | .checkAcceptsUnlocked =>
      { s with cachedAcceptOk := s.keyInMemory }
  | .lockAndPurge =>
      { s with keyInMemory := false, logHasSecret := false }
  | .appendUsingCachedAccept =>
      if s.cachedAcceptOk then { s with logHasSecret := true } else s
  | .appendUnderLockCheckingAccepts =>
      if s.keyInMemory then { s with logHasSecret := true } else s

def runActivity (s : ActivityLockState) (ops : List ActivityInterleaveOp) : ActivityLockState :=
  ops.foldl stepActivity s

theorem buggy_unlocked_accepts_leaks_filename :
    let trace : List ActivityInterleaveOp :=
      [.checkAcceptsUnlocked, .lockAndPurge, .appendUsingCachedAccept]
    let st := runActivity initActivityLock trace
    st.keyInMemory = false ∧ st.logHasSecret = true := by
  decide

theorem fixed_locked_accepts_zero_post_lock_leak (ops : List ActivityInterleaveOp)
    (hSafeOps : ∀ op ∈ ops, op ≠ .appendUsingCachedAccept) :
    let st := runActivity initActivityLock ops
    st.keyInMemory = false → st.logHasSecret = false := by
  have hStep : ∀ (s : ActivityLockState) (op : ActivityInterleaveOp),
      op ≠ .appendUsingCachedAccept →
      (s.keyInMemory = false → s.logHasSecret = false) →
      ((stepActivity s op).keyInMemory = false → (stepActivity s op).logHasSecret = false) := by
    intro s op hNotBug hInv hLocked
    cases op with
    | checkAcceptsUnlocked =>
      simp [stepActivity] at hLocked ⊢
      exact hInv hLocked
    | lockAndPurge =>
      simp [stepActivity]
    | appendUsingCachedAccept =>
      exact absurd rfl hNotBug
    | appendUnderLockCheckingAccepts =>
      cases hk : s.keyInMemory with
      | false =>
        simp [stepActivity, hk] at hLocked ⊢
        exact hInv hk
      | true =>
        simp [stepActivity, hk] at hLocked
  have hRun : ∀ (os : List ActivityInterleaveOp) (s : ActivityLockState),
      (∀ op ∈ os, op ≠ .appendUsingCachedAccept) →
      (s.keyInMemory = false → s.logHasSecret = false) →
      ((runActivity s os).keyInMemory = false → (runActivity s os).logHasSecret = false) := by
    intro os
    induction os with
    | nil => intro s _ h; exact h
    | cons op rest ih =>
      intro s hSafe hInv
      exact ih (stepActivity s op)
        (fun x hx => hSafe x (by simp [hx]))
        (hStep s op (hSafe op (by simp)) hInv)
  exact hRun ops initActivityLock hSafeOps (by intro h; simp [initActivityLock] at h)

/-! ## Section 4: `LocalCleanup.Verified` Partial-Hydration 3-Valued Safety -/

inductive PlaceholderSyncState where
  | verifiedInSync
  | notInSyncDirty
  | indeterminateUnknown
  deriving DecidableEq, Repr

structure LocalFileProbe where
  isCloudTag       : Bool
  hasRecallOffline : Bool
  syncState        : PlaceholderSyncState
  deriving DecidableEq, Repr

def allowCleanupDeleteBuggy (p : LocalFileProbe) : Bool :=
  p.isCloudTag && p.hasRecallOffline

def allowCleanupDeleteFixed (p : LocalFileProbe) : Bool :=
  p.isCloudTag && p.hasRecallOffline && (p.syncState == .verifiedInSync)

theorem buggy_probe_allows_unsynced_partial_delete :
    let partialDirty : LocalFileProbe :=
      { isCloudTag := true, hasRecallOffline := true, syncState := .notInSyncDirty }
    allowCleanupDeleteBuggy partialDirty = true ∧
    allowCleanupDeleteFixed partialDirty = false := by
  decide

theorem fixed_cleanup_never_deletes_unsynced (p : LocalFileProbe)
    (hUnsynced : p.syncState ≠ .verifiedInSync) :
    allowCleanupDeleteFixed p = false := by
  unfold allowCleanupDeleteFixed
  have hNe : (p.syncState == .verifiedInSync) = false := beq_false_of_ne hUnsynced
  simp [hNe]

end AiFactory.Formal.ResumableUploadAndSessionSafety
