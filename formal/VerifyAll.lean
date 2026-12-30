import VfsStateMinimization
import DokanSafetyContract
import VaultDeleteSafety
import LicenseAndSisterKeyContract
import CryptomatorChunkArithmetic
import DokanIntervalAndEpoch
import SyncReplayAndDecisionQuotient
import DriveNameCodecAndDeleteSafety
import ResumableUploadAndSessionSafety
import EmitGoldenVectors

/-!
# VerifyAll — Unified Verification Entrypoint & Executable Conformance Vectors

Imports all 9 pure-math & data-safety formal specification modules (11 modules total including
`VerifyAll` and `EmitGoldenVectors`) and verifies executable conformance vectors inside the Lean 4
kernel (`#guard` / `example := rfl`).

End-to-end `Lean.Environment` kernel auditing (0 custom `axiom`, 0 `unsafe`, 0 `sorryAx`,
strictly standard kernel axioms `propext`, `Quot.sound`, `Classical.choice`, verified
module/theorem lower bounds across every local `.olean` module including `VerifyAll`, and
live Roslyn AST snapshot checks against `CryptDrive` & `PlainDrive`) is executed out-of-band
by `Test-FormalProofs.ps1` via an ephemeral `__KernelAuditDriver.lean`.
-/

open AiFactory.Formal.VfsStateMinimization
open AiFactory.Formal.DokanSafetyContract
open AiFactory.Formal.VaultDeleteSafety
open AiFactory.Formal.LicenseAndSisterKeyContract
open AiFactory.Formal.CryptomatorChunkArithmetic
open AiFactory.Formal.DokanIntervalAndEpoch
open AiFactory.Formal.SyncReplayAndDecisionQuotient
open AiFactory.Formal.DriveNameCodecAndDeleteSafety
open AiFactory.Formal.ResumableUploadAndSessionSafety

/-! ## Executable Conformance Vectors (`#guard` & `rfl`) -/

-- 1a. VfsStateMinimization (Part A): Dokan PendingSave 4-state Mealy/Moore contract
#guard (stepStage .queued .beginSending) == (.sending, false)
#guard (stepStage .sending .retire) == (.retiredWhileSending, false)
#guard (stepStage .retiredWhileSending .endSending) == (.wiped, true)
#guard (stepStage .wiped .retire) == (.wiped, false)
#guard wipeCount .queued [.beginSending, .retire, .endSending, .retire, .endSending] == 1
#guard mealyWipeTrace .sending [.retire, .endSending] != mealyWipeTrace .wiped [.retire, .endSending]
#guard toSaveStage { sending := true, removed := false, wiped := true } == none
#guard toSaveStage { sending := false, removed := true, wiped := false } == none

-- 1b. VfsStateMinimization (Part B): CloudFiles 9-bit PathMark MoveFileState
example :
    let oldP : VfsPath := ["vault", "a.txt"]
    let newP : VfsPath := ["vault", "b.txt"]
    let store : UnifiedPathMarkStore := fun p =>
      if p == oldP then
        { emptyMarks with retry := true, sending := true, keptCheck := true }
      else if p == newP then
        { emptyMarks with unpinned := true, pending := true }
      else
        emptyMarks
    let store' := moveFileState store oldP newP false
    (store' oldP).retry = false ∧
    (store' oldP).sending = true ∧
    (store' oldP).keptCheck = true ∧
    (store' newP).unpinned = false ∧
    (store' newP).retry = true ∧
    (store' newP).pending = true := by
  exact ⟨rfl, rfl, rfl, rfl, rfl, rfl⟩

-- 2. DokanSafetyContract: A-01 buggy counterexample vs fixed S4-4 + queue/handle separation
#guard
  let a01Trace : List DokanOp :=
    [ .writeRam 4096
    , .cleanupParentReplaced
    , .bgRetryQuotaError
    , .bgRetryOk ]
  let stBuggy := runDokanOpsBuggyA01 initialDokanState a01Trace
  let stFixed := runDokanOps initialDokanState a01Trace
  (.replacedParentF2 1 ∈ stBuggy.commits) &&
  !(.replacedParentF2 1 ∈ stFixed.commits) &&
  (.rootConflictRescue 1 ∈ stFixed.commits) &&
  heldPlaintextBytes stFixed == 0

#guard
  let s1 := runDokanOps initialDokanState [.writeRam 2048, .cleanupTransientError, .disposeHandle]
  s1.handleOpen == false && s1.pendingQueue.isSome && heldPlaintextBytes s1 == 2048

-- 2b. DokanSafetyContract (Part 2): Astra A-01 transient failure + parent F1->F2 + cache refresh
#guard
  let a01TransientTrace : List ParentBoundOp :=
    [ .writeThenTransientFail
    , .replaceParent folderF2
    , .refreshCache
    , .retryFlush ]
  let stBuggy := runParentBoundBuggy initialParentBoundState a01TransientTrace
  let stFixedFlush := runParentBoundFixed initialParentBoundState a01TransientTrace
  let stFixedConflict := runParentBoundFixed initialParentBoundState
    [ .writeThenTransientFail
    , .replaceParent folderF2
    , .refreshCache
    , .probeParentIdMismatch
    , .retryQuotaFail
    , .retryTransientFail
    , .conflictCopySave ]
  stBuggy.commits == [.writtenToFolder folderF2 1] &&
  countWritesToFolder folderF2 stFixedFlush.commits == 0 &&
  stFixedFlush.commits == [.rescuedToRoot 1] &&
  countWritesToFolder folderF2 stFixedConflict.commits == 0 &&
  stFixedConflict.commits == [.rescuedToRoot 1]

example := @a01_buggy_dropped_parent_id_after_transient_fail_writes_to_F2
example := @bound_parent_id_after_transient_fail_rescues_to_root_never_F2

-- 2c. DokanSafetyContract (Part 3): Multi-generation pending queue conservation (Astra P0)
#guard
  let multiTrace : List MultiGenOp :=
    [ .acceptEditAndQueueTransient 1024
    , .acceptEditAndQueueTransient 2048
    , .retryHeadOk
    , .retryHeadOk ]
  let stBuggy := runMultiGenBuggySingleSlot initialMultiGenState multiTrace
  let stFixed := runMultiGen initialMultiGenState multiTrace
  !stBuggy.commits.any (fun c => c.gen == 1) &&
  stFixed.commits.any (fun c => c == .rootConflictRescue 1) &&
  stFixed.commits.any (fun c => c == .primaryOriginalParent 2)

example := @buggy_single_slot_queue_drops_earlier_generation
example := @multi_generation_earlier_pending_marked_conflict_copy_only
example := @multi_generation_pending_preserves_all_accepted_edits

-- 3. VaultDeleteSafety: direct ambiguous .c9s + replaced/ambiguous ancestors + recursive subtree
#guard
  let sub : DirId → List DirId := fun d => if d == 999 then [1001, 1002] else []
  let ambTarget : VaultDeleteRequest :=
    { ancestors := []
      target    := { markerKind := .c9sAmbiguous, dirId := some 999, fileId := some 7 } }
  let replacedAnc : VaultDeleteRequest :=
    { ancestors := [{ markerKind := .normalDir, expectedDirId := some 10, liveDirId := some 55 }]
      target    := { markerKind := .normalDir, dirId := some 999, fileId := none } }
  let cleanDir : VaultDeleteRequest :=
    { ancestors := [{ markerKind := .c9sDir, expectedDirId := some 10, liveDirId := some 10 }]
      target    := { markerKind := .normalDir, dirId := some 20, fileId := none } }
  naiveDelete sub ambTarget == .executed [999, 1001, 1002] &&
  guardedDelete sub ambTarget == .rejectedUnsafe &&
  naiveDeleteDirectOnly sub replacedAnc == .executed [999, 1001, 1002] &&
  guardedDelete sub replacedAnc == .rejectedUnsafe &&
  guardedDelete sub cleanDir == .executed [20]

-- 4. LicenseAndSisterKeyContract: 2:error -> 1:granted & post-purchase grace
#guard
  let s1 := runLicenseEvents initialLicenseState
    [ ⟨2, .networkOrComError⟩
    , ⟨1, .granted⟩ ]
  s1.status == .licensed && s1.appliedTicket == 1

#guard
  let s2 := runLicenseEvents initialLicenseState
    [ ⟨1, .purchaseConfirmed⟩
    , ⟨2, .notEntitled⟩ ]
  s2.status == .licensed && s2.appliedTicket == 2 && s2.purchaseGraceActive == true

-- 5. CryptomatorChunkArithmetic: Format 8 constants, bijection, 29-byte jump, 28 forbidden gaps, Range Read, Int64 domain
#guard headerSize == 68
#guard payloadChunkSize == 32768
#guard chunkOverhead == 28
#guard sealedChunkSize == 32796
#guard encodePlaintextSize 0 == 68
#guard encodePlaintextSize 32768 == 32864
#guard encodePlaintextSize 32769 == 32893
#guard encodePlaintextSize maxExactPlaintextInt64 == int64MaxValue
#guard encodePlaintextSize (maxExactPlaintextInt64 + 1) > int64MaxValue
#guard decodeCiphertextSize 69 == none
#guard decodeCiphertextSize 96 == none
#guard decodeCiphertextSize 97 == some 1
#guard (ciphertextRange 100000 32768 10).firstChunk == 1
#guard (ciphertextRange 100000 32768 10).lastChunk == 1

-- 6. DokanIntervalAndEpoch: interval measure, contiguous head, 512-gen forget derivation & registration fence
#guard intervalLengthSum [(10, 25), (30, 40)] == 25
#guard derivedContiguousEnd [(0, 4096), (8192, 12288)] == 4096
#guard derivedContiguousEnd [(4096, 8192)] == 0
#guard
  let st := runForgets initialForgetTable [["a"], ["b", "c"], ["d"]]
  touchedSinceDerived st 0 ["b", "c", "x"] == true &&
  touchedSinceDerived st 0 ["z"] == false &&
  touchedSinceDerived st 2 ["b", "c"] == false

-- 7. SyncReplayAndDecisionQuotient: hierarchical homomorphic op-log & 7-quotient SyncDecision
#guard
  let a : SyncPath := ["a.txt"]
  let b : SyncPath := ["b.txt"]
  let disk : DiskMap := applySyncOp (.setBaseline a 10) (fun _ => none)
  let ops1 : List SyncOp := [.setBaseline a 20, .movePrefix a b, .movePrefix a b]
  let ops2 : List SyncOp := [.removeBaseline a, .setBaseline b 99, .movePrefix a b]
  recoverUnreadLog (recordUnreadOps [] ops1) disk b == some 20 &&
  recoverUnreadLog (recordUnreadOps [] ops2) disk b == some 99

#guard
  let anc : SyncBaseline :=
    { isBound := true, remoteId := 1, remoteRevision := 1, plainSha256 := some 100, localFileId := some 7 }
  let loc : LocalEvidence := { kind := .content, sha256 := some 200, fileId := some 7 }
  let remPending : RemoteEvidence := { revision := some 2, sha256 := none, objectId := some 1 }
  let remDiff    : RemoteEvidence := { revision := some 2, sha256 := some 300, objectId := some 1 }
  decideSync (some anc) loc remPending == .compareContent &&
  decideSync (some anc) loc remDiff == .keepBoth

-- 8. DriveNameCodecAndDeleteSafety: reserved names, Quote parity, Bidi U+200E round-trip, hidden docs/shortcuts & fileId-bound delete
#guard
  let sample : List CharClass := [.plain 1, .quote, .letterU, lrmChar, .asciiDot]
  isSafeName (toWinLegacy sample) == false &&
  isSafeName (toWin sample) == true &&
  toDrive (toWin sample) == sample &&
  toWin [conStem] != toWin [.quote, conStem] &&
  toDrive (toWin [conStem]) == [conStem] &&
  toDrive (toWin [.quote, conStem]) == [.quote, conStem]

#guard
  let e1 : DriveEntry := { fileId := 1, parentId := 9, name := "x", versionToken := 1, kind := .normalFile }
  let e2 : DriveEntry := { fileId := 2, parentId := 9, name := "x", versionToken := 1, kind := .normalFile }
  let e3 : DriveEntry := { fileId := 3, parentId := 9, name := "x", versionToken := 1, kind := .normalFile }
  (idBoundDelete [e1, e2, e3]
    [ { fileId := 1, parentId := 9, versionToken := 1 }
    , { fileId := 2, parentId := 9, versionToken := 1 }
    , { fileId := 3, parentId := 9, versionToken := 1 } ]).isEmpty

-- 9. ResumableUploadAndSessionSafety: position conservation, PutChunk step machine, ReadCore growth, RecoverPendingCommit, ActivityLog, LocalCleanup
#guard
  let st := runUploadStream (initUploadStream 64) [.writeBytes 20, .writeBytes 50, .flushChunk, .writeBytes 10]
  st.sent + st.filled == st.totalWritten

#guard
  let s0 : PutChunkState := { offset := 0, chunkLen := 0, total := some 0, attempt := 0 }
  runPutChunk s0 [.http308 0, .http200 77] == .completedItem 77 &&
  readCoreGrowthBuggy 0 200 100 150 == false &&
  readCoreGrowthFixed 0 200 100 150 == true

#guard
  let d := diskAtCommitCrash (some 1) 2 (some 10) 11 .afterMoveBeforeGrant
  recoverPendingCommit d == .ok { plan := none, liveClient := some 1, recordGrant := some 10 }

#guard allowCleanupDeleteFixed { isCloudTag := true, hasRecallOffline := true, syncState := .notInSyncDirty } == false
#guard allowCleanupDeleteFixed { isCloudTag := true, hasRecallOffline := true, syncState := .verifiedInSync } == true
