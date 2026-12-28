import CryptomatorChunkArithmetic
import SyncReplayAndDecisionQuotient
import VfsStateMinimization
import LicenseAndSisterKeyContract
import UiVisualParityAndLayoutContract

/-!
# EmitGoldenVectors — Deterministic Lean `#eval` Golden Conformance Vector Generator

Computes all differential-testing golden conformance vectors DIRECTLY from the verified Lean 4
specification functions (zero hand-written JSON!). Consumed by `Test-FormalProofs.ps1` to:
1. Emit `ai-factory/formal/golden-vectors.json` (`-EmitGoldenVectors`), and
2. Fail-Closed verify on every formal proof run that `golden-vectors.json` matches the live
   Lean `#eval` output byte-for-byte (`GOLDEN_VECTORS_STALE` on any drift).
-/

namespace AiFactory.Formal.EmitGoldenVectors

open AiFactory.Formal.CryptomatorChunkArithmetic
open AiFactory.Formal.SyncReplayAndDecisionQuotient
open AiFactory.Formal.VfsStateMinimization
open AiFactory.Formal.LicenseAndSisterKeyContract
open AiFactory.Formal.UiVisualParityAndLayoutContract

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

/-! ## 5. `sisterKeyContract` Vectors -/

private def allNavPages : List NavPage :=
  [.vaults, .account, .general, .updates, .about]

private def navPageName : NavPage → String
  | .vaults  => "Vaults"
  | .account => "Account"
  | .general => "General"
  | .updates => "Updates"
  | .about   => "About"

private def renderSisterKeySnapshot (stepName : String) (s : SisterKeyState) : String :=
  let allTabsOpen := allNavPages.all (fun p => !isNavLocked s p)
  let lockedPages := allNavPages.filter (isNavLocked s)
  let lockedJson := "[" ++ ", ".intercalate (lockedPages.map (fun p => jsonStr (navPageName p))) ++ "]"
  "{\"step\": " ++ jsonStr stepName ++
    ", \"ownClientConfigured\": " ++ jsonBool s.ownClientConfigured ++
    ", \"isLicensed\": " ++ jsonBool s.isLicensed ++
    ", \"sisterClient\": " ++ jsonOptNat s.sisterClient ++
    ", \"dismissedSisterClient\": " ++ jsonOptNat s.dismissedSisterClient ++
    ", \"shouldAutoPrompt\": " ++ jsonBool (shouldAutoPrompt s) ++
    ", \"sisterOfferable\": " ++ jsonBool (isSisterOfferable s) ++
    ", \"allTabsOpen\": " ++ jsonBool allTabsOpen ++
    ", \"lockedPages\": " ++ lockedJson ++ "}"

private def renderSisterKeyContract : String :=
  let s0 : SisterKeyState :=
    { ownClientConfigured := false
      hasActiveSession := false
      hasUnreadSession := false
      hasRegisteredVaults := false
      sisterClient := some 101
      dismissedSisterClient := none
      isLicensed := true }
  let s1 := stepSisterKey s0 .startupDefer
  let s2 := stepSisterKey s1 (.startupClose true)   -- window hide / exit & re-show with same sister key 101
  let s3 := stepSisterKey s2 (.activateFromSettings false)
  let s4 := stepSisterKey s3 (.updateSisterClient (some 202))
  let s5 := stepSisterKey s4 (.activateFromSettings true)
  let sTrial : SisterKeyState := { s0 with isLicensed := false }
  let rows :=
    [ renderSisterKeySnapshot "licensed_initial_sister101" s0
    , renderSisterKeySnapshot "after_later_defer_sister101" s1
    , renderSisterKeySnapshot "after_hide_and_reshow_sister101" s2
    , renderSisterKeySnapshot "after_failed_settings_activate_sister101" s3
    , renderSisterKeySnapshot "after_sister_key_updated_to_202" s4
    , renderSisterKeySnapshot "after_verified_settings_activate_202" s5
    , renderSisterKeySnapshot "trial_unlicensed_sister101" sTrial
    ]
  jsonArr "  " rows

/-! ## 6. `pathMarkMovesWithFile` Vectors (All 9 `PathMark` Bits Directly Evaluated via `moveFileState`) -/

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

/-! ## 7. `uiVisualParity` Vectors (Canonical Shell, Vaults Scene Tree, Dialog Footer & Idempotent Connect) -/

private def jsonNatArr (xs : List Nat) : String :=
  "[" ++ ", ".intercalate (xs.map toString) ++ "]"

private def jsonStrArr (xs : List String) : String :=
  "[" ++ ", ".intercalate (xs.map jsonStr) ++ "]"

private def onboardingActionName : OnboardingActionKind → String
  | .restoreLink           => "RestoreLink"
  | .purchaseAccentButton  => "PurchaseAccentButton"
  | .setupWizardButton     => "SetupWizardButton"
  | .importSisterKeyButton => "ImportSisterKeyButton"

private def onboardingLayoutKindName : OnboardingCardLayout → String
  | .horizontal3Col _ _ _  => "Horizontal3Col"
  | .stackedRow1Col1 _ _ _ => "StackedRow1Col1"

private def onboardingLayoutActions : OnboardingCardLayout → List OnboardingActionKind
  | .horizontal3Col _ _ acts  => acts
  | .stackedRow1Col1 _ _ acts => acts

private def vaultsBlockName : VaultsVisualBlock → String
  | .pageTitleOnly                => "PageTitleOnly"
  | .licenseOnboardingCard _      => "LicenseOnboardingCard"
  | .vaultTopButtons _ _          => "VaultTopButtons"
  | .demoAccountGroup _           => "DemoAccountGroup"
  | .realAccountGroups cnt _      => "RealAccountGroups(" ++ toString cnt ++ ")"
  | .signedOutPrompt              => "SignedOutPrompt"

private def settingsPresentationName : Option VaultSettingsPresentation → String
  | some (.modalWindow w)       => "ModalWindow(" ++ toString w ++ ")"
  | some .upgradePromptDialog   => "UpgradePromptDialog"
  | some .inlineCardExpansion   => "InlineCardExpansion"
  | none                        => "None"

private def fittedSizeSpecCases : List (String × Nat × Nat × Nat × Nat × Nat × Nat) :=
  [ ("explorer_1366x720_clampsHeightTo704", 1120, 720, 500, 340, 1366, 720)
  , ("explorer_1152x752_exactCanonical",     1120, 720, 500, 340, 1152, 752)
  , ("main_1280x672_exactCanonical",          924, 612, 680, 480, 1280, 672)
  , ("main_1024x600_smallMarginClamp",        924, 612, 680, 480, 1024, 600)
  , ("main_600x400_belowMinClampsToArea",     924, 612, 680, 480,  600, 400)
  , ("wizard_1366x720_exactCanonical",        820, 620, 660, 490, 1366, 720)
  ]

#guard fittedSizeSpecCases.length == 6

private def footerOrientationName : FooterOrientation → String
  | .horizontalUniform => "HorizontalUniform"
  | .verticalUniform   => "VerticalUniform"

private def vaultsPagePatternSpecs : List (String × VaultsPageState) :=
  [ ("unlicensed_noApi_noSister",  { licensed := false, apiVerified := false, hasSisterKey := false, activeAccountGroups := 0 })
  , ("unlicensed_noApi_hasSister", { licensed := false, apiVerified := false, hasSisterKey := true,  activeAccountGroups := 0 })
  , ("unlicensed_apiVerified",     { licensed := false, apiVerified := true,  hasSisterKey := false, activeAccountGroups := 0 })
  , ("licensed_twoAccounts",       { licensed := true,  apiVerified := true,  hasSisterKey := false, activeAccountGroups := 2 })
  ]

#guard vaultsPagePatternSpecs.length == 4

private def dialogFooterSpecs : List (String × Nat × List Nat) :=
  [ ("screenshot1_demoPrompt",          dialogMaxHorizontalWidth, screenshot1DemoPromptReqWidths)
  , ("screenshot3_wizardConfirm",       dialogMaxHorizontalWidth, screenshot3WizardConfirmReqWidths)
  , ("short_twoButtons_minWidthFloor",  dialogMaxHorizontalWidth, [80, 96])
  , ("long_multilingual_verticalStack", dialogMaxHorizontalWidth, [260, 220, 210])
  ]

#guard dialogFooterSpecs.length == 4

private def renderUiVisualParity : String :=
  let sp := canonicalShellSpec.spacing
  let shellJson :=
    "{\"mainWidth\": " ++ toString canonicalShellSpec.mainWindow.wanted.width ++
      ", \"mainHeight\": " ++ toString canonicalShellSpec.mainWindow.wanted.height ++
      ", \"navPaneWidth\": " ++ toString canonicalShellSpec.navPaneWidth ++
      ", \"paneToggleVisible\": " ++ jsonBool canonicalShellSpec.paneToggleVisible ++
      ", \"headerHeight\": " ++ toString canonicalShellSpec.headerHeight ++
      ", \"contentGutterH\": " ++ toString canonicalShellSpec.contentGutterH ++
      ", \"explorerWidth\": " ++ toString canonicalShellSpec.explorerWindow.wanted.width ++
      ", \"explorerHeight\": " ++ toString canonicalShellSpec.explorerWindow.wanted.height ++
      ", \"wizardWidth\": " ++ toString canonicalShellSpec.wizardWindow.wanted.width ++
      ", \"wizardHeight\": " ++ toString canonicalShellSpec.wizardWindow.wanted.height ++
      ", \"settingsModalWidth\": " ++ toString canonicalShellSpec.settingsModalWidth ++
      ", \"dialogBtnMinWidth\": " ++ toString canonicalShellSpec.dialogBtnMinWidth ++
      ", \"dialogBtnSingleLineHeight\": " ++ toString canonicalShellSpec.dialogBtnLineHeight ++
      ", \"fluentSpacing\": {\"pageMarginH\": " ++ toString sp.pageMarginH ++
      ", \"sectionGap\": " ++ toString sp.sectionGap ++
      ", \"cardGap\": " ++ toString sp.cardGap ++
      ", \"cardPadH\": " ++ toString sp.cardPadH ++
      ", \"cardPadV\": " ++ toString sp.cardPadV ++
      ", \"buttonGap\": " ++ toString sp.buttonGap ++
      ", \"footerPadH\": " ++ toString sp.footerPadH ++
      ", \"footerPadV\": " ++ toString sp.footerPadV ++ "}}"
  let vaultsRows := vaultsPagePatternSpecs.map fun (caseName, st) =>
    let blocks := projectVaultsPage st
    let onboardingLayoutJson :=
      if st.licensed then "null"
      else jsonStr (onboardingLayoutKindName (projectOnboardingCardLayout st.apiVerified st.hasSisterKey))
    let onboardingActionsJson :=
      if st.licensed then "[]"
      else jsonStrArr ((onboardingLayoutActions (projectOnboardingCardLayout st.apiVerified st.hasSisterKey)).map onboardingActionName)
    let settingsPres := settingsPresentationName (projectVaultsInteraction st [.clickSettings 1]).presentation
    "{\"case\": " ++ jsonStr caseName ++
      ", \"licensed\": " ++ jsonBool st.licensed ++
      ", \"apiVerified\": " ++ jsonBool st.apiVerified ++
      ", \"hasSisterKey\": " ++ jsonBool st.hasSisterKey ++
      ", \"activeAccountGroups\": " ++ toString st.activeAccountGroups ++
      ", \"blocks\": " ++ jsonStrArr (blocks.map vaultsBlockName) ++
      ", \"onboardingLayout\": " ++ onboardingLayoutJson ++
      ", \"onboardingActions\": " ++ onboardingActionsJson ++
      ", \"settingsPresentation\": " ++ jsonStr settingsPres ++ "}"
  let footerRows := dialogFooterSpecs.map fun (caseName, maxW, reqs) =>
    let lay := layoutDialogFooter maxW reqs
    "{\"case\": " ++ jsonStr caseName ++
      ", \"maxHorizontalDialogW\": " ++ toString maxW ++
      ", \"reqWidths\": " ++ jsonNatArr reqs ++
      ", \"orientation\": " ++ jsonStr (footerOrientationName lay.orientation) ++
      ", \"dialogWidth\": " ++ toString lay.dialogWidth ++
      ", \"allocWidths\": " ++ jsonNatArr (lay.buttons.map (·.allocWidth)) ++
      ", \"heights\": " ++ jsonNatArr (lay.buttons.map (·.height)) ++
      ", \"rows\": " ++ jsonNatArr (lay.buttons.map (·.row)) ++ "}"
  let connCases : List (String × Bool × Nat × ExplorerLoopState × ExplorerLoopState) :=
    [ ("fixed_alreadyConnected", true,  5,
        iterateStep stepExplorerFixed 1 (openExplorerState true 5),
        iterateStep stepExplorerFixed 2 (openExplorerState true 5))
    , ("fixed_disconnected",     false, 5,
        iterateStep stepExplorerFixed 1 (openExplorerState false 5),
        iterateStep stepExplorerFixed 2 (openExplorerState false 5))
    , ("buggy_alreadyConnected", true,  5,
        iterateStep stepExplorerBuggy 1 (openExplorerState true 5),
        iterateStep stepExplorerBuggy 2 (openExplorerState true 5))
    ]
  let connRows := connCases.map fun (caseName, initConn, initEpoch, s1, s2) =>
    "{\"case\": " ++ jsonStr caseName ++
      ", \"initialConnected\": " ++ jsonBool initConn ++
      ", \"initialEpoch\": " ++ toString initEpoch ++
      ", \"afterStep1\": {\"connected\": " ++ jsonBool s1.connected ++
      ", \"epoch\": " ++ toString s1.epoch ++
      ", \"pendingLoads\": " ++ toString s1.pendingLoads ++
      ", \"rendered\": " ++ jsonBool s1.rendered ++ "}" ++
      ", \"afterStep2\": {\"connected\": " ++ jsonBool s2.connected ++
      ", \"epoch\": " ++ toString s2.epoch ++
      ", \"pendingLoads\": " ++ toString s2.pendingLoads ++
      ", \"rendered\": " ++ jsonBool s2.rendered ++ "}}"
  let fittedRows := fittedSizeSpecCases.map fun (caseName, w, h, minW, minH, areaW, areaH) =>
    let fit := fittedSize w h minW minH areaW areaH
    "{\"case\": " ++ jsonStr caseName ++
      ", \"wantedW\": " ++ toString w ++
      ", \"wantedH\": " ++ toString h ++
      ", \"minW\": " ++ toString minW ++
      ", \"minH\": " ++ toString minH ++
      ", \"areaW\": " ++ toString areaW ++
      ", \"areaH\": " ++ toString areaH ++
      ", \"expectedW\": " ++ toString fit.width ++
      ", \"expectedH\": " ++ toString fit.height ++ "}"
  "{\n" ++
  "    \"canonicalShell\": " ++ shellJson ++ ",\n" ++
  "    \"fittedSizeCases\": " ++ jsonArr "    " fittedRows ++ ",\n" ++
  "    \"vaultsPageProjections\": " ++ jsonArr "    " vaultsRows ++ ",\n" ++
  "    \"dialogFooterLayouts\": " ++ jsonArr "    " footerRows ++ ",\n" ++
  "    \"idempotentConnectTransitions\": " ++ jsonArr "    " connRows ++ "\n" ++
  "  }"

/-! ## 8. `explorerInteraction` Vectors (Band Stage, Marquee, Shift Range, Focus Shortcuts & Tab Isolation) -/

private def bandStageName : BandSelectionStage → String
  | .idle         => "Idle"
  | .clickPending => "ClickPending"
  | .dragging     => "Dragging"

private def allBandStages : List BandSelectionStage :=
  [.idle, .clickPending, .dragging]

private def bandOpSpecs : List (String × Int × Int × BandSelectionOp) :=
  [ ("PointerDown",      0,  0, .pointerDown)
  , ("PointerMoveSmall", 1,  1, .pointerMove 1 1)
  , ("PointerMoveDragX", 2,  0, .pointerMove 2 0)
  , ("PointerMoveDragY", 0, -3, .pointerMove 0 (-3))
  , ("PointerUp",        0,  0, .pointerUp)
  , ("Cancel",           0,  0, .cancel)
  ]

private def explorerViewport : UiRect :=
  { left := 0, top := 40, right := 600, bottom := 400 }

private def explorerSampleRows : List ExplorerItemSpec :=
  [ { id := 1, bounds := { left := 0, top := 44,  right := 580, bottom := 72  }, isGhost := false }
  , { id := 2, bounds := { left := 0, top := 76,  right := 580, bottom := 104 }, isGhost := false }
  , { id := 3, bounds := { left := 0, top := 108, right := 580, bottom := 136 }, isGhost := true  }
  , { id := 4, bounds := { left := 0, top := 140, right := 580, bottom := 168 }, isGhost := false }
  , { id := 5, bounds := { left := 0, top := 420, right := 580, bottom := 448 }, isGhost := false }
  ]

private structure MarqueeVectorSpec where
  name           : String
  stage          : BandSelectionStage
  anchor         : UiPoint
  current        : UiPoint
  ctrl           : Bool
  itemCheckBoxes : Bool
  initial        : List Nat

private def marqueeVectorSpecs : List MarqueeVectorSpec :=
  [ { name := "replace_skipsGhostAndOffscreen"
      stage := .dragging, anchor := { x := 10, y := 50 }, current := { x := 200, y := 150 }
      ctrl := false, itemCheckBoxes := false, initial := [1] }
  , { name := "additive_checkboxes_keepsInitial"
      stage := .dragging, anchor := { x := 10, y := 145 }, current := { x := 200, y := 160 }
      ctrl := false, itemCheckBoxes := true, initial := [1] }
  , { name := "additive_ctrl_keepsInitial"
      stage := .dragging, anchor := { x := 10, y := 145 }, current := { x := 200, y := 160 }
      ctrl := true, itemCheckBoxes := false, initial := [1] }
  , { name := "midDragShrink_unselectsNonInitial"
      stage := .dragging, anchor := { x := 10, y := 50 }, current := { x := 200, y := 60 }
      ctrl := false, itemCheckBoxes := true, initial := [1] }
  , { name := "emptyClick_clears_whenCheckBoxesOff"
      stage := .clickPending, anchor := { x := 10, y := 200 }, current := { x := 11, y := 201 }
      ctrl := false, itemCheckBoxes := false, initial := [1, 2] }
  , { name := "emptyClick_clears_whenCheckBoxesOn"
      stage := .clickPending, anchor := { x := 10, y := 200 }, current := { x := 11, y := 201 }
      ctrl := false, itemCheckBoxes := true, initial := [1, 2] }
  , { name := "emptyClick_ctrlPreservesInitialNonGhost"
      stage := .clickPending, anchor := { x := 10, y := 200 }, current := { x := 11, y := 201 }
      ctrl := true, itemCheckBoxes := true, initial := [1, 2, 3] }
  , { name := "viewportClamp_neverBleedsHeaderOrOffscreen"
      stage := .dragging, anchor := { x := -50, y := -20 }, current := { x := 700, y := 500 }
      ctrl := false, itemCheckBoxes := false, initial := [] }
  ]

#guard marqueeVectorSpecs.length == 8

private structure ShiftRangeVectorSpec where
  name   : String
  anchor : Nat
  target : Nat
  ctrl   : Bool
  prior  : List Nat

private def shiftRangeVectorSpecs : List ShiftRangeVectorSpec :=
  [ { name := "forward_1_to_4_skipsGhost", anchor := 1, target := 4, ctrl := false, prior := [] }
  , { name := "reverse_4_to_1_skipsGhost", anchor := 4, target := 1, ctrl := false, prior := [] }
  , { name := "ctrlAdditive_preservesPriorOutsideRange", anchor := 3, target := 4, ctrl := true, prior := [1] }
  , { name := "ghostOnlyRange_selectsEmpty", anchor := 2, target := 2, ctrl := false, prior := [] }
  ]

#guard shiftRangeVectorSpecs.length == 4

private def focusZoneName : ExplorerFocusZone → String
  | .itemsList          => "ItemsList"
  | .folderTree         => "FolderTree"
  | .commandBarButton   => "CommandBarButton"
  | .searchBox          => "SearchBox"
  | .addressBox         => "AddressBox"
  | .inlineRenameEditor => "InlineRenameEditor"

private def shortcutKindName : ExplorerShortcutKind → String
  | .listItemMutation => "ListItemMutation"
  | .folderPaste      => "FolderPaste"
  | .globalNav        => "GlobalNav"

private def allFocusZones : List ExplorerFocusZone :=
  [.itemsList, .folderTree, .commandBarButton, .searchBox, .addressBox, .inlineRenameEditor]

private def allShortcutKinds : List ExplorerShortcutKind :=
  [.listItemMutation, .folderPaste, .globalNav]

private def renderUiRectJson (r : UiRect) : String :=
  "{\"left\": " ++ toString r.left ++
    ", \"top\": " ++ toString r.top ++
    ", \"right\": " ++ toString r.right ++
    ", \"bottom\": " ++ toString r.bottom ++ "}"

private def renderExplorerInteraction : String :=
  let stageRows := allBandStages.flatMap fun st =>
    bandOpSpecs.map fun (opName, dx, dy, op) =>
      let nxt := stepBandStage st op
      let (captured, visible) := observeBandStage nxt
      "{\"stage\": " ++ jsonStr (bandStageName st) ++
        ", \"op\": " ++ jsonStr opName ++
        ", \"dx\": " ++ toString dx ++
        ", \"dy\": " ++ toString dy ++
        ", \"nextStage\": " ++ jsonStr (bandStageName nxt) ++
        ", \"pointerCaptured\": " ++ jsonBool captured ++
        ", \"bandVisible\": " ++ jsonBool visible ++ "}"
  let marqueeRows := marqueeVectorSpecs.map fun mc =>
    let clamped := clampBandToViewport explorerViewport mc.anchor mc.current
    let selected := releaseBandSelection mc.stage explorerSampleRows explorerViewport clamped
      mc.ctrl mc.itemCheckBoxes mc.initial
    "{\"case\": " ++ jsonStr mc.name ++
      ", \"stage\": " ++ jsonStr (bandStageName mc.stage) ++
      ", \"anchorX\": " ++ toString mc.anchor.x ++
      ", \"anchorY\": " ++ toString mc.anchor.y ++
      ", \"currentX\": " ++ toString mc.current.x ++
      ", \"currentY\": " ++ toString mc.current.y ++
      ", \"ctrl\": " ++ jsonBool mc.ctrl ++
      ", \"itemCheckBoxes\": " ++ jsonBool mc.itemCheckBoxes ++
      ", \"initialSelection\": " ++ jsonNatArr mc.initial ++
      ", \"clampedBand\": " ++ renderUiRectJson clamped ++
      ", \"expectedSelectedIds\": " ++ jsonNatArr selected ++ "}"
  let shiftRows := shiftRangeVectorSpecs.map fun sc =>
    let selected := selectShiftRange explorerSampleRows sc.anchor sc.target sc.ctrl sc.prior
    "{\"case\": " ++ jsonStr sc.name ++
      ", \"anchor\": " ++ toString sc.anchor ++
      ", \"target\": " ++ toString sc.target ++
      ", \"ctrl\": " ++ jsonBool sc.ctrl ++
      ", \"prior\": " ++ jsonNatArr sc.prior ++
      ", \"expectedSelectedIds\": " ++ jsonNatArr selected ++ "}"
  let shortcutRows := allFocusZones.flatMap fun zone =>
    [false, true].flatMap fun locked =>
      allShortcutKinds.map fun kind =>
        "{\"focusZone\": " ++ jsonStr (focusZoneName zone) ++
          ", \"vaultLocked\": " ++ jsonBool locked ++
          ", \"shortcutKind\": " ++ jsonStr (shortcutKindName kind) ++
          ", \"expectedSafeAllowed\": " ++ jsonBool (allowShortcutSafe zone locked kind) ++
          ", \"buggyTextOnlyAllowed\": " ++ jsonBool (allowShortcutBuggyTextOnly zone locked kind) ++ "}"
  let locA1 : ExplorerLocation := { accountId := 1, folderPath := "/" }
  let locB1 : ExplorerLocation := { accountId := 2, folderPath := "/" }
  let locA2 : ExplorerLocation := { accountId := 1, folderPath := "/sub" }
  let tabSt0 : SafeTabbedExplorerState :=
    { activeTabId := 1
      panes :=
        [ { tabId := 1, location := locA1, selectedPaths := [] }
        , { tabId := 2, location := locB1, selectedPaths := [] } ] }
  let tabSt1 := runSafeTabs tabSt0 [.setActiveSelection ["foo.txt"]]
  let tabSt2 := runSafeTabs tabSt1 [.switchTab 2]
  let tabSt3 := runSafeTabs tabSt2 [.switchTab 1]
  let tabSt4 := runSafeTabs tabSt3 [.navigateActive locA2]
  let buggySt0 : BuggyTabbedExplorerState :=
    { activeTabId := 1
      panes :=
        [ { tabId := 1, location := locA1, selectedPaths := ["Report.pdf"] }
        , { tabId := 2, location := locB1, selectedPaths := [] } ]
      globalSelectedPaths := ["Report.pdf"] }
  let buggySt1 := buggyCrossTabRebuild buggySt0 2 ["Report.pdf", "Budget.xlsx"]
  let buggyTabBSel := match buggySt1.panes.find? (fun p => p.tabId == 2) with
    | some p => p.selectedPaths
    | none   => []
  let tabRows :=
    [ "{\"step\": \"select_foo_on_tabA_acc1\", \"activeTabId\": " ++ toString tabSt1.activeTabId ++
        ", \"tabASelection\": " ++ jsonStrArr (paneSelection tabSt1 1) ++
        ", \"tabBSelection\": " ++ jsonStrArr (paneSelection tabSt1 2) ++ "}"
    , "{\"step\": \"switch_to_tabB_acc2_noLeak\", \"activeTabId\": " ++ toString tabSt2.activeTabId ++
        ", \"tabASelection\": " ++ jsonStrArr (paneSelection tabSt2 1) ++
        ", \"tabBSelection\": " ++ jsonStrArr (paneSelection tabSt2 2) ++ "}"
    , "{\"step\": \"return_to_tabA_acc1_preserved\", \"activeTabId\": " ++ toString tabSt3.activeTabId ++
        ", \"tabASelection\": " ++ jsonStrArr (paneSelection tabSt3 1) ++
        ", \"tabBSelection\": " ++ jsonStrArr (paneSelection tabSt3 2) ++ "}"
    , "{\"step\": \"navigate_tabA_to_sub_clearsSelection\", \"activeTabId\": " ++ toString tabSt4.activeTabId ++
        ", \"tabASelection\": " ++ jsonStrArr (paneSelection tabSt4 1) ++
        ", \"tabBSelection\": " ++ jsonStrArr (paneSelection tabSt4 2) ++ "}"
    , "{\"step\": \"buggy_crossTabRebuild_leaks_ReportPdf\", \"activeTabId\": " ++ toString buggySt1.activeTabId ++
        ", \"buggyTabBSelection\": " ++ jsonStrArr buggyTabBSel ++
        ", \"safeTabBSelection\": " ++ jsonStrArr (paneSelection tabSt2 2) ++ "}"
    ]
  "{\n" ++
  "    \"dragThresholdDip\": " ++ toString dragThresholdDip ++ ",\n" ++
  "    \"viewport\": " ++ renderUiRectJson explorerViewport ++ ",\n" ++
  "    \"bandStageTransitions\": " ++ jsonArr "    " stageRows ++ ",\n" ++
  "    \"marqueeCases\": " ++ jsonArr "    " marqueeRows ++ ",\n" ++
  "    \"shiftRangeCases\": " ++ jsonArr "    " shiftRows ++ ",\n" ++
  "    \"focusShortcutCases\": " ++ jsonArr "    " shortcutRows ++ ",\n" ++
  "    \"tabIsolationCases\": " ++ jsonArr "    " tabRows ++ "\n" ++
  "  }"

/-! ## Unified Deterministic JSON Renderer -/

def renderGoldenVectorsJson : String :=
  "{\n" ++
  "  \"schemaVersion\": 1,\n" ++
  "  \"generatedBy\": \"Lean 4.37.1 EmitGoldenVectors (#eval)\",\n" ++
  "  \"cryptomatorSizes\": " ++ renderCryptomatorSizes ++ ",\n" ++
  "  \"syncDecisions\": " ++ renderSyncDecisions ++ ",\n" ++
  "  \"syncStateReplay\": " ++ renderSyncStateReplay ++ ",\n" ++
  "  \"saveStageTransitions\": " ++ renderSaveStageTransitions ++ ",\n" ++
  "  \"sisterKeyContract\": " ++ renderSisterKeyContract ++ ",\n" ++
  "  \"pathMarkMovesWithFile\": " ++ renderPathMarkMovesWithFile ++ ",\n" ++
  "  \"uiVisualParity\": " ++ renderUiVisualParity ++ ",\n" ++
  "  \"explorerInteraction\": " ++ renderExplorerInteraction ++ "\n" ++
  "}"

end AiFactory.Formal.EmitGoldenVectors
