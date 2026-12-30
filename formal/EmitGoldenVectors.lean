import CryptomatorChunkArithmetic
import SyncReplayAndDecisionQuotient
import VfsStateMinimization
import LicenseAndSisterKeyContract

/-!
# EmitGoldenVectors — Deterministic Lean `#eval` Golden Conformance Vector Generator

Computes all pure-math & data-safety differential-testing golden conformance vectors DIRECTLY from the
verified Lean 4 specification functions (zero hand-written JSON!). Consumed by `Test-FormalProofs.ps1` to:
1. Emit `ai-factory/formal/golden-vectors.json` (`-EmitGoldenVectors`), and
2. Fail-Closed verify on every formal proof run that `golden-vectors.json` matches the live
   Lean `#eval` output byte-for-byte (`GOLDEN_VECTORS_STALE` on any drift).
-/

namespace AiFactory.Formal.EmitGoldenVectors

open AiFactory.Formal.CryptomatorChunkArithmetic
open AiFactory.Formal.SyncReplayAndDecisionQuotient
open AiFactory.Formal.VfsStateMinimization
open AiFactory.Formal.LicenseAndSisterKeyContract

/-! ## Minimal Deterministic JSON Formatting Helpers -/

private def jsonEscape (s : String) : String :=
  let rec go : List Char → List Char
    | [] => []
    | '\\' :: cs => '\\' :: '\\' :: go cs
    | '"'  :: cs => '\\' :: '"'  :: go cs
    | '\n' :: cs => '\\' :: 'n'  :: go cs
    | '\r' :: cs => '\\' :: 'r'  :: go cs
    | '\t' :: cs => '\\' :: 't'  :: go cs
    | c    :: cs => c :: go cs
  String.ofList (go s.toList)

private def jsonStr (s : String) : String :=
  "\"" ++ jsonEscape s ++ "\""

private def jsonBool (b : Bool) : String :=
  if b then "true" else "false"

private def jsonOptNat : Option Nat → String
  | none   => "null"
  | some n => toString n

private def jsonArr (indent : String) (items : List String) : String :=
  if items.isEmpty then "[]"
  else
    let innerIndent := indent ++ "  "
    let body := ",\n".intercalate (items.map fun x => innerIndent ++ x)
    "[\n" ++ body ++ "\n" ++ indent ++ "]"

private def pathToStr (p : SyncPath) : String :=
  "/".intercalate p

/-! ## 1. `cryptomatorSizes` Vectors -/

private def validPlaintextInputs : List Nat :=
  [0, 1, 2, 28, 32767, 32768, 32769, 65535, 65536, 65537, 1048576, maxExactPlaintextInt64]

private def invalidCiphertextInputs : List Nat :=
  [0, 1, 67, 69, 96, 32865, 32892]

private def rangeInputs : List (Nat × Nat × Nat) :=
  [ (0,       0,      0)
  , (100,     0,      0)
  , (100,     0,      1)
  , (32768,   0,      32768)
  , (32769,   32767,  2)
  , (100000,  32768,  10)
  , (100000,  32768,  32769)
  , (100000,  90000,  50000)
  , (65536,   65535,  1)
  , (1048576, 100000, 200000)
  ]

private def renderCryptomatorSizes : String :=
  let validPairs := validPlaintextInputs.map fun p =>
    let c := encodePlaintextSize p
    let valid := decodeCiphertextSize c == some p
    "{\"plaintext\": " ++ toString p ++ ", \"ciphertext\": " ++ toString c ++ ", \"valid\": " ++ jsonBool valid ++ "}"
  let invalidPairs := invalidCiphertextInputs.map fun c =>
    let valid := (decodeCiphertextSize c).isSome
    "{\"ciphertext\": " ++ toString c ++ ", \"valid\": " ++ jsonBool valid ++ "}"
  let ranges := rangeInputs.map fun (p, off, cnt) =>
    let r := ciphertextRange p off cnt
    let cSize := encodePlaintextSize p
    "{\"plaintextSize\": " ++ toString p ++
      ", \"ciphertextSize\": " ++ toString cSize ++
      ", \"offset\": " ++ toString off ++
      ", \"count\": " ++ toString cnt ++
      ", \"fromByte\": " ++ toString r.fromByte ++
      ", \"toByte\": " ++ toString r.toByte ++
      ", \"firstChunk\": " ++ toString r.firstChunk ++
      ", \"lastChunk\": " ++ toString r.lastChunk ++ "}"
  "{\n" ++
  "    \"validPairs\": " ++ jsonArr "    " validPairs ++ ",\n" ++
  "    \"invalidCiphertextSizes\": " ++ jsonArr "    " invalidPairs ++ ",\n" ++
  "    \"ciphertextRanges\": " ++ jsonArr "    " ranges ++ "\n" ++
  "  }"

/-! ## 2. `syncDecisions` Vectors (36 Realizable Cases Covering All 7 Quotient Classes) -/

private def localKindName : LocalKind → String
  | .noData  => "NoData"
  | .inSync  => "InSync"
  | .content => "Content"
  | .unknown => "Unknown"

private def syncActionName : SyncAction → String
  | .nothing        => "Nothing"
  | .takeVault      => "TakeVault"
  | .sendLocal      => "SendLocal"
  | .keepBoth       => "KeepBoth"
  | .pending        => "Pending"
  | .compareContent => "CompareContent"

private def quotientName : DecisionQuotient → String
  | .qNothing          => "qNothing"
  | .qTakeVault        => "qTakeVault"
  | .qSendLocal        => "qSendLocal"
  | .qKeepBoth         => "qKeepBoth"
  | .qPending          => "qPending"
  | .qCompareUnbound   => "qCompareUnbound"
  | .qCompareDivergent => "qCompareDivergent"

/-- 36 realizable `SyncDecisionFlags` cases spanning all 4 `LocalKind`s and all 7 `DecisionQuotient` classes. -/
private def syncDecisionInputs : List SyncDecisionFlags :=
  [ -- Unknown (4 cases -> qPending)
    { kind := .unknown, hasBoundAnc := false, sameFile := false, remoteUnchanged := false, localMatchesAnc := false, hasRemoteSha := false, remoteEqLocal := false }
  , { kind := .unknown, hasBoundAnc := true,  sameFile := true,  remoteUnchanged := true,  localMatchesAnc := false, hasRemoteSha := false, remoteEqLocal := false }
  , { kind := .unknown, hasBoundAnc := true,  sameFile := true,  remoteUnchanged := false, localMatchesAnc := false, hasRemoteSha := true,  remoteEqLocal := false }
  , { kind := .unknown, hasBoundAnc := true,  sameFile := false, remoteUnchanged := false, localMatchesAnc := false, hasRemoteSha := false, remoteEqLocal := false }
    -- NoData (6 cases: unbound, bound-unchanged same/diff, bound-changed same/diff, with/without remote sha)
  , { kind := .noData,  hasBoundAnc := false, sameFile := false, remoteUnchanged := false, localMatchesAnc := false, hasRemoteSha := false, remoteEqLocal := false }
  , { kind := .noData,  hasBoundAnc := false, sameFile := false, remoteUnchanged := false, localMatchesAnc := false, hasRemoteSha := true,  remoteEqLocal := false }
  , { kind := .noData,  hasBoundAnc := true,  sameFile := true,  remoteUnchanged := true,  localMatchesAnc := false, hasRemoteSha := false, remoteEqLocal := false }
  , { kind := .noData,  hasBoundAnc := true,  sameFile := false, remoteUnchanged := true,  localMatchesAnc := false, hasRemoteSha := false, remoteEqLocal := false }
  , { kind := .noData,  hasBoundAnc := true,  sameFile := true,  remoteUnchanged := false, localMatchesAnc := false, hasRemoteSha := false, remoteEqLocal := false }
  , { kind := .noData,  hasBoundAnc := true,  sameFile := false, remoteUnchanged := false, localMatchesAnc := false, hasRemoteSha := false, remoteEqLocal := false }
    -- InSync (6 cases: unbound, bound-unchanged same/diff, bound-changed same/diff)
  , { kind := .inSync,  hasBoundAnc := false, sameFile := false, remoteUnchanged := false, localMatchesAnc := false, hasRemoteSha := false, remoteEqLocal := false }
  , { kind := .inSync,  hasBoundAnc := false, sameFile := false, remoteUnchanged := false, localMatchesAnc := false, hasRemoteSha := true,  remoteEqLocal := false }
  , { kind := .inSync,  hasBoundAnc := true,  sameFile := true,  remoteUnchanged := true,  localMatchesAnc := false, hasRemoteSha := false, remoteEqLocal := false }
  , { kind := .inSync,  hasBoundAnc := true,  sameFile := false, remoteUnchanged := true,  localMatchesAnc := false, hasRemoteSha := false, remoteEqLocal := false }
  , { kind := .inSync,  hasBoundAnc := true,  sameFile := true,  remoteUnchanged := false, localMatchesAnc := false, hasRemoteSha := false, remoteEqLocal := false }
  , { kind := .inSync,  hasBoundAnc := true,  sameFile := false, remoteUnchanged := false, localMatchesAnc := false, hasRemoteSha := false, remoteEqLocal := false }
    -- Content + Unbound (3 cases -> qCompareUnbound, qNothing, qPending)
  , { kind := .content, hasBoundAnc := false, sameFile := false, remoteUnchanged := false, localMatchesAnc := false, hasRemoteSha := false, remoteEqLocal := false }
  , { kind := .content, hasBoundAnc := false, sameFile := false, remoteUnchanged := false, localMatchesAnc := false, hasRemoteSha := true,  remoteEqLocal := true  }
  , { kind := .content, hasBoundAnc := false, sameFile := false, remoteUnchanged := false, localMatchesAnc := false, hasRemoteSha := true,  remoteEqLocal := false }
    -- Content + Bound + RemoteUnchanged (6 cases -> qNothing, qSendLocal across sameFile/localMatchesAnc/hasRemoteSha)
  , { kind := .content, hasBoundAnc := true,  sameFile := true,  remoteUnchanged := true,  localMatchesAnc := true,  hasRemoteSha := false, remoteEqLocal := false }
  , { kind := .content, hasBoundAnc := true,  sameFile := true,  remoteUnchanged := true,  localMatchesAnc := true,  hasRemoteSha := true,  remoteEqLocal := true  }
  , { kind := .content, hasBoundAnc := true,  sameFile := false, remoteUnchanged := true,  localMatchesAnc := true,  hasRemoteSha := false, remoteEqLocal := false }
  , { kind := .content, hasBoundAnc := true,  sameFile := true,  remoteUnchanged := true,  localMatchesAnc := false, hasRemoteSha := false, remoteEqLocal := false }
  , { kind := .content, hasBoundAnc := true,  sameFile := true,  remoteUnchanged := true,  localMatchesAnc := false, hasRemoteSha := true,  remoteEqLocal := false }
  , { kind := .content, hasBoundAnc := true,  sameFile := false, remoteUnchanged := true,  localMatchesAnc := false, hasRemoteSha := false, remoteEqLocal := false }
    -- Content + Bound + RemoteChanged (11 cases -> qNothing, qTakeVault, qCompareDivergent, qKeepBoth)
  , { kind := .content, hasBoundAnc := true,  sameFile := true,  remoteUnchanged := false, localMatchesAnc := true,  hasRemoteSha := false, remoteEqLocal := false }
  , { kind := .content, hasBoundAnc := true,  sameFile := true,  remoteUnchanged := false, localMatchesAnc := true,  hasRemoteSha := true,  remoteEqLocal := true  }
  , { kind := .content, hasBoundAnc := true,  sameFile := true,  remoteUnchanged := false, localMatchesAnc := true,  hasRemoteSha := true,  remoteEqLocal := false }
  , { kind := .content, hasBoundAnc := true,  sameFile := false, remoteUnchanged := false, localMatchesAnc := true,  hasRemoteSha := false, remoteEqLocal := false }
  , { kind := .content, hasBoundAnc := true,  sameFile := false, remoteUnchanged := false, localMatchesAnc := true,  hasRemoteSha := true,  remoteEqLocal := true  }
  , { kind := .content, hasBoundAnc := true,  sameFile := false, remoteUnchanged := false, localMatchesAnc := true,  hasRemoteSha := true,  remoteEqLocal := false }
  , { kind := .content, hasBoundAnc := true,  sameFile := true,  remoteUnchanged := false, localMatchesAnc := false, hasRemoteSha := false, remoteEqLocal := false }
  , { kind := .content, hasBoundAnc := true,  sameFile := true,  remoteUnchanged := false, localMatchesAnc := false, hasRemoteSha := true,  remoteEqLocal := true  }
  , { kind := .content, hasBoundAnc := true,  sameFile := true,  remoteUnchanged := false, localMatchesAnc := false, hasRemoteSha := true,  remoteEqLocal := false }
  , { kind := .content, hasBoundAnc := true,  sameFile := false, remoteUnchanged := false, localMatchesAnc := false, hasRemoteSha := false, remoteEqLocal := false }
  , { kind := .content, hasBoundAnc := true,  sameFile := false, remoteUnchanged := false, localMatchesAnc := false, hasRemoteSha := true,  remoteEqLocal := false }
  ]

private def allSevenQuotientsCovered : Bool :=
  let qs := syncDecisionInputs.map toQuotientFlags
  [DecisionQuotient.qNothing, .qTakeVault, .qSendLocal, .qKeepBoth, .qPending, .qCompareUnbound, .qCompareDivergent].all
    (fun q => qs.contains q)

#guard syncDecisionInputs.length == 36
#guard allSevenQuotientsCovered == true

private def renderSyncDecisions : String :=
  let rows := syncDecisionInputs.map fun f =>
    let act := decideOnFlags f
    let q := toQuotientFlags f
    "{\"kind\": " ++ jsonStr (localKindName f.kind) ++
      ", \"hasBoundAnc\": " ++ jsonBool f.hasBoundAnc ++
      ", \"sameFile\": " ++ jsonBool f.sameFile ++
      ", \"remoteUnchanged\": " ++ jsonBool f.remoteUnchanged ++
      ", \"localMatchesAnc\": " ++ jsonBool f.localMatchesAnc ++
      ", \"hasRemoteSha\": " ++ jsonBool f.hasRemoteSha ++
      ", \"remoteEqLocal\": " ++ jsonBool f.remoteEqLocal ++
      ", \"expectedAction\": " ++ jsonStr (syncActionName act) ++
      ", \"quotientClass\": " ++ jsonStr (quotientName q) ++ "}"
  jsonArr "  " rows

/-! ## 3. `syncStateReplay` Vectors (8 Compound Replay Scenarios) -/

private structure ReplayScenario where
  name        : String
  initialDisk : List (SyncPath × BaselineVal)
  unreadOps   : List SyncOp

private def replayScenarios : List ReplayScenario :=
  [ { name := "doubleMovePreservesPending"
      initialDisk := [(["a.txt"], 10)]
      unreadOps := [.setBaseline ["a.txt"] 20, .movePrefix ["a.txt"] ["b.txt"], .movePrefix ["a.txt"] ["b.txt"]] }
  , { name := "tombstoneMoveDoesNotClobberDestination"
      initialDisk := [(["a.txt"], 10)]
      unreadOps := [.removeBaseline ["a.txt"], .setBaseline ["b.txt"] 99, .movePrefix ["a.txt"] ["b.txt"]] }
  , { name := "p210MoveClearsDestinationTombstone"
      initialDisk := [(["a.txt"], 11), (["b.txt"], 22)]
      unreadOps := [.removeBaseline ["b.txt"], .movePrefix ["a.txt"] ["b.txt"]] }
  , { name := "subtreeMoveAndForget"
      initialDisk := [(["dir1", "sub", "f.txt"], 1), (["dir1", "old", "g.txt"], 2), (["keep.txt"], 3)]
      unreadOps := [.setBaseline ["dir1", "sub", "f.txt"] 20, .movePrefix ["dir1"] ["dir2"], .forgetPrefix ["dir2", "old"]] }
  , { name := "duplicateForgetIdempotent"
      initialDisk := [(["d", "a.txt"], 1), (["d", "b.txt"], 2), (["other.txt"], 3)]
      unreadOps := [.forgetPrefix ["d"], .forgetPrefix ["d"], .setBaseline ["d", "c.txt"] 4] }
  , { name := "selfMoveNoop"
      initialDisk := [(["x.txt"], 5)]
      unreadOps := [.movePrefix ["x.txt"] ["x.txt"], .setBaseline ["y.txt"] 6] }
  , { name := "chainRenamePreservesValue"
      initialDisk := [(["a.txt"], 1)]
      unreadOps := [.setBaseline ["a.txt"] 2, .movePrefix ["a.txt"] ["b.txt"], .movePrefix ["b.txt"] ["c.txt"], .removeBaseline ["a.txt"]] }
  , { name := "overwriteThenMoveThenRemove"
      initialDisk := [(["p", "1.txt"], 10), (["q", "1.txt"], 20)]
      unreadOps := [.movePrefix ["p"] ["q"], .removeBaseline ["q", "1.txt"], .setBaseline ["p", "2.txt"] 30] }
  ]

#guard replayScenarios.length == 8

private def renderDiskEntries (entries : List (SyncPath × BaselineVal)) : String :=
  if entries.isEmpty then "{}"
  else
    let pairs := entries.map fun (p, v) => jsonStr (pathToStr p) ++ ": " ++ toString v
    "{ " ++ ", ".intercalate pairs ++ " }"

private def renderSyncOpJson : SyncOp → String
  | .setBaseline p v =>
      "{\"op\": \"setBaseline\", \"path\": " ++ jsonStr (pathToStr p) ++ ", \"val\": " ++ toString v ++ "}"
  | .removeBaseline p =>
      "{\"op\": \"removeBaseline\", \"path\": " ++ jsonStr (pathToStr p) ++ "}"
  | .forgetPrefix pre =>
      "{\"op\": \"forgetPrefix\", \"prefix\": " ++ jsonStr (pathToStr pre) ++ "}"
  | .movePrefix a b =>
      "{\"op\": \"movePrefix\", \"from\": " ++ jsonStr (pathToStr a) ++ ", \"to\": " ++ jsonStr (pathToStr b) ++ "}"

private def renderSyncStateReplay : String :=
  let rows := replayScenarios.map fun sc =>
    let expected := runSyncOpsList sc.initialDisk sc.unreadOps
    let opsJson := "[" ++ ", ".intercalate (sc.unreadOps.map renderSyncOpJson) ++ "]"
    "{\"name\": " ++ jsonStr sc.name ++
      ", \"initialDisk\": " ++ renderDiskEntries sc.initialDisk ++
      ", \"unreadOps\": " ++ opsJson ++
      ", \"expectedFinalBaselines\": " ++ renderDiskEntries expected ++ "}"
  jsonArr "  " rows

/-! ## 4. `saveStageTransitions` Vectors (All 4 Stages × All 3 Ops = 12) -/

private def saveStageName : SaveStage → String
  | .queued              => "Queued"
  | .sending             => "Sending"
  | .retiredWhileSending => "RetiredWhileSending"
  | .wiped               => "Wiped"

private def saveOpName : SaveOp → String
  | .beginSending => "BeginSending"
  | .retire       => "Retire"
  | .endSending   => "EndSending"

private def allSaveStages : List SaveStage :=
  [.queued, .sending, .retiredWhileSending, .wiped]

private def allSaveOps : List SaveOp :=
  [.beginSending, .retire, .endSending]

private def renderSaveStageTransitions : String :=
  let rows := allSaveStages.flatMap fun st =>
    allSaveOps.map fun op =>
      let (nextSt, wipeBuf) := stepStage st op
      "{\"stage\": " ++ jsonStr (saveStageName st) ++
        ", \"op\": " ++ jsonStr (saveOpName op) ++
        ", \"nextStage\": " ++ jsonStr (saveStageName nextSt) ++
        ", \"returnsBufferToWipe\": " ++ jsonBool wipeBuf ++ "}"
  jsonArr "  " rows

/-! ## 5. `pathMarkMovesWithFile` Vectors (All 9 `PathMark` Bits Directly Evaluated via `moveFileState`) -/

private def pathMarkSpecs : List (String × PathMarks) :=
  [ ("Pending",             { emptyMarks with pending := true })
  , ("Retry",               { emptyMarks with retry := true })
  , ("ChangedElsewhere",    { emptyMarks with changedElsewhere := true })
  , ("ChangedWhileSending", { emptyMarks with changedWhileSending := true })
  , ("Unpinned",            { emptyMarks with unpinned := true })
  , ("DeletedWhileSending", { emptyMarks with deletedWhileSending := true })
  , ("RenamedFolder",       { emptyMarks with renamedFolder := true })
  , ("Sending",             { emptyMarks with sending := true })
  , ("KeptCheck",           { emptyMarks with keptCheck := true })
  ]

#guard pathMarkSpecs.length == 9

private def evalPathMarkMovesWithFile (singleBit : PathMarks) : Bool :=
  let oldP : VfsPath := ["vault", "a.txt"]
  let newP : VfsPath := ["vault", "b.txt"]
  let store : UnifiedPathMarkStore := fun p => if p == oldP then singleBit else emptyMarks
  let moved := moveFileState store oldP newP false
  moved newP == singleBit && moved oldP == emptyMarks

#guard (pathMarkSpecs.filter (fun (_, m) => evalPathMarkMovesWithFile m)).length == 5
#guard (pathMarkSpecs.filter (fun (_, m) => !evalPathMarkMovesWithFile m)).length == 4

private def renderPathMarkMovesWithFile : String :=
  let rows := pathMarkSpecs.map fun (bitName, singleBit) =>
    "{\"bit\": " ++ jsonStr bitName ++
      ", \"movesWithFile\": " ++ jsonBool (evalPathMarkMovesWithFile singleBit) ++ "}"
  jsonArr "  " rows

/-! ## Unified Deterministic JSON Renderer -/

def renderGoldenVectorsJson : String :=
  "{\n" ++
  "  \"schemaVersion\": 1,\n" ++
  "  \"generatedBy\": \"Lean 4.37.1 EmitGoldenVectors (#eval)\",\n" ++
  "  \"cryptomatorSizes\": " ++ renderCryptomatorSizes ++ ",\n" ++
  "  \"syncDecisions\": " ++ renderSyncDecisions ++ ",\n" ++
  "  \"syncStateReplay\": " ++ renderSyncStateReplay ++ ",\n" ++
  "  \"saveStageTransitions\": " ++ renderSaveStageTransitions ++ ",\n" ++
  "  \"pathMarkMovesWithFile\": " ++ renderPathMarkMovesWithFile ++ "\n" ++
  "}"

end AiFactory.Formal.EmitGoldenVectors
