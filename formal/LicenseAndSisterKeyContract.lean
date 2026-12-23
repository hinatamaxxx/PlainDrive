/-!
# LicenseAndSisterKeyContract — 1:1 `StoreLicense.cs` & `CryptDriveWindow.cs` / `Vaults.cs` Models

Formally models the exact C# production code and proves:

- **Part A (`StoreLicense.cs:240-307` — `A-07`)**:
  1. Strict inequality ticket gate `ev.ticket > s.appliedTicket` (initial `appliedTicket = 0`,
     issued tickets `≥ 1`), identity transition on `.networkOrComError` (never advances
     `appliedTicket`), and post-purchase Store cache sync grace `purchaseGraceActive`.
  2. `store_fail_closed_on_error` & `store_never_licensed_without_granted`.
  3. `stale_ticket_ignored_after_intervening` — After an answered ticket `t_new > s.appliedTicket`,
     any late event with `t_old ≤ t_new` is ignored even after arbitrary intervening events.
  4. `error_on_newer_ticket_does_not_block_valid_older_unapplied_ticket` — Because
     `.networkOrComError` does NOT advance `appliedTicket`, `2:error → 1:granted` still
     accepts ticket `1` and transitions to `.licensed` (matching `StoreLicense.cs:248-252`).
  5. `purchase_grace_protects_against_stale_not_entitled` — Immediately after
     `.purchaseConfirmed`, a stale Store `.notEntitled` reply does not falsely revoke license.

- **Part B (`CryptDriveWindow.cs:1252`, `CryptDriveWindow.cs:1872` & `CryptDriveWindow.Vaults.cs:2944` — `A-08` & `A-09`)**:
  6. Exact 5-page `NavPage` enum and exact 4-condition `isNavLocked` formula:
     `s.isLicensed && isInitialSetupLocked s && !isSisterSetupDeferred s && page != .vaults`,
     where `isInitialSetupLocked` matches `CryptDriveWindow.cs:1872`:
     `!s.ownClientConfigured && !s.hasActiveSession && !s.hasUnreadSession && !s.hasRegisteredVaults`.
  7. `unlicensed_trial_all_nav_pages_open`, `vaults_tab_always_open`,
     `registered_vaults_or_unread_session_unlocks_all_nav`,
     `licensed_initial_setup_locks_non_vaults_until_deferred`,
     `app_exit_never_persists_deferral`.
  8. `activateFromSettings (verifiedOk : Bool)`: verification failure/cancel (`verifiedOk = false`)
     never sets `ownClientConfigured = true` and never clears `dismissedSisterClient`;
     only `verifiedOk = true ∧ sisterClient.isSome` configures `ownClientConfigured = true`
     and clears `dismissedSisterClient = none`.
-/

namespace AiFactory.Formal.LicenseAndSisterKeyContract

/-! ## Part A: Microsoft Store License (`StoreLicense.cs:240-307`) -/

inductive LicenseStatus where
  | trialUnverified
  | licensed
  | revoked
  deriving DecidableEq, Repr

inductive StoreOutcome where
  | granted
  | notEntitled
  | networkOrComError
  | purchaseConfirmed
  deriving DecidableEq, Repr

structure LicenseEvent where
  ticket  : Nat
  outcome : StoreOutcome
  deriving DecidableEq, Repr

structure StoreLicenseState where
  status              : LicenseStatus
  appliedTicket       : Nat
  purchaseGraceActive : Bool
  deriving DecidableEq, Repr

def initialLicenseState : StoreLicenseState :=
  { status              := .trialUnverified
    appliedTicket       := 0
    purchaseGraceActive := false }

/-- Exact 1:1 model of `StoreLicense.RefreshCoreAsync` + `Set` (`StoreLicense.cs:240-307`):
    - `.networkOrComError` is an identity transition (never touches `status` or `appliedTicket`).
    - Answered replies require strict inequality `ev.ticket > s.appliedTicket`.
    - `.purchaseConfirmed` sets `status := .licensed` and activates `purchaseGraceActive := true`.
    - `.notEntitled` while `purchaseGraceActive = true` advances `appliedTicket` without
      falsely revoking the freshly confirmed purchase. -/
def applyLicenseEvent (s : StoreLicenseState) (ev : LicenseEvent) : StoreLicenseState :=
  match ev.outcome with
  | .networkOrComError =>
      s
  | .purchaseConfirmed =>
      if ev.ticket > s.appliedTicket then
        { status := .licensed, appliedTicket := ev.ticket, purchaseGraceActive := true }
      else
        s
  | .granted =>
      if ev.ticket > s.appliedTicket then
        { status := .licensed, appliedTicket := ev.ticket, purchaseGraceActive := false }
      else
        s
  | .notEntitled =>
      if ev.ticket > s.appliedTicket then
        if s.purchaseGraceActive then
          { s with appliedTicket := ev.ticket }
        else
          let nextStatus :=
            match s.status with
            | .licensed => .revoked
            | other     => other
          { status := nextStatus, appliedTicket := ev.ticket, purchaseGraceActive := false }
      else
        s

def runLicenseEvents (s : StoreLicenseState) (events : List LicenseEvent) : StoreLicenseState :=
  events.foldl applyLicenseEvent s

/-! ### Theorem 1: Store License Fail-Closed on Error & Without Grant -/

theorem store_error_is_identity (s : StoreLicenseState) (ticket : Nat) :
    applyLicenseEvent s ⟨ticket, .networkOrComError⟩ = s := rfl

theorem store_fail_closed_on_error (tickets : List Nat) :
    ∀ s : StoreLicenseState,
      s.status ≠ .licensed →
      (runLicenseEvents s (tickets.map (fun t => ⟨t, .networkOrComError⟩))).status ≠ .licensed := by
  induction tickets with
  | nil =>
    intro s hUnlic
    exact hUnlic
  | cons t rest ih =>
    intro s hUnlic
    simpa [runLicenseEvents, applyLicenseEvent] using ih s hUnlic

theorem store_never_licensed_without_granted (events : List LicenseEvent) :
    ∀ s : StoreLicenseState,
      s.status ≠ .licensed →
      (∀ ev ∈ events, ev.outcome ≠ .granted ∧ ev.outcome ≠ .purchaseConfirmed) →
      (runLicenseEvents s events).status ≠ .licensed := by
  induction events with
  | nil =>
    intro s hUnlic _
    exact hUnlic
  | cons ev rest ih =>
    intro s hUnlic hNoGrant
    have hHead := hNoGrant ev (by simp)
    have hTail : ∀ e ∈ rest, e.outcome ≠ .granted ∧ e.outcome ≠ .purchaseConfirmed :=
      fun e he => hNoGrant e (by simp [he])
    have hStep : (applyLicenseEvent s ev).status ≠ .licensed := by
      cases ho : ev.outcome with
      | granted => exact absurd ho hHead.1
      | purchaseConfirmed => exact absurd ho hHead.2
      | networkOrComError => simpa [applyLicenseEvent, ho] using hUnlic
      | notEntitled =>
        unfold applyLicenseEvent
        simp only [ho]
        by_cases hgt : ev.ticket > s.appliedTicket
        · by_cases hGrace : s.purchaseGraceActive = true
          · simpa [hgt, hGrace] using hUnlic
          · cases hs : s.status with
            | licensed => exact absurd hs hUnlic
            | trialUnverified => simp [hgt, hGrace]
            | revoked => simp [hgt, hGrace]
        · simpa [hgt] using hUnlic
    exact ih (applyLicenseEvent s ev) hStep hTail

/-! ### Theorem 2: Strict Monotonic Ticket Ordering (`ev.ticket > s.appliedTicket`) -/

theorem stale_ticket_ignored_direct (s : StoreLicenseState) (ev : LicenseEvent)
    (hStale : ev.ticket ≤ s.appliedTicket) :
    applyLicenseEvent s ev = s := by
  rcases ev with ⟨ticket, outcome⟩
  dsimp only at hStale
  have hNotGt : ¬ (ticket > s.appliedTicket) := by omega
  cases outcome <;> simp [applyLicenseEvent, hNotGt]

theorem applyLicenseEvent_ticket_monotone (s : StoreLicenseState) (ev : LicenseEvent) :
    s.appliedTicket ≤ (applyLicenseEvent s ev).appliedTicket := by
  rcases ev with ⟨ticket, outcome⟩
  cases outcome with
  | networkOrComError => simp [applyLicenseEvent]
  | purchaseConfirmed =>
    unfold applyLicenseEvent; dsimp only; by_cases h : ticket > s.appliedTicket <;> simp [h] <;> omega
  | granted =>
    unfold applyLicenseEvent; dsimp only; by_cases h : ticket > s.appliedTicket <;> simp [h] <;> omega
  | notEntitled =>
    unfold applyLicenseEvent; dsimp only
    by_cases h : ticket > s.appliedTicket
    · by_cases hg : s.purchaseGraceActive = true <;> simp [h, hg] <;> omega
    · simp [h]

theorem stale_ticket_ignored_after_intervening (intervening : List LicenseEvent)
    (s : StoreLicenseState) (t_new t_old : Nat) (o_new o_old : StoreOutcome)
    (hAnswered : o_new ≠ .networkOrComError)
    (hFresh : t_new > s.appliedTicket) (hStale : t_old ≤ t_new) :
    let sMid := runLicenseEvents (applyLicenseEvent s ⟨t_new, o_new⟩) intervening
    applyLicenseEvent sMid ⟨t_old, o_old⟩ = sMid := by
  have hMonoList : ∀ (evs : List LicenseEvent) (st : StoreLicenseState),
      st.appliedTicket ≤ (runLicenseEvents st evs).appliedTicket := by
    intro evs
    induction evs with
    | nil => intro st; exact Nat.le_refl _
    | cons e rest ih =>
      intro st
      exact Nat.le_trans (applyLicenseEvent_ticket_monotone st e) (ih (applyLicenseEvent st e))
  have hAfterTicket : (applyLicenseEvent s ⟨t_new, o_new⟩).appliedTicket = t_new := by
    cases o_new with
    | networkOrComError => exact absurd rfl hAnswered
    | purchaseConfirmed => simp [applyLicenseEvent, hFresh]
    | granted => simp [applyLicenseEvent, hFresh]
    | notEntitled =>
      by_cases hg : s.purchaseGraceActive = true <;> simp [applyLicenseEvent, hFresh, hg]
  have hLe := hMonoList intervening (applyLicenseEvent s ⟨t_new, o_new⟩)
  rw [hAfterTicket] at hLe
  apply stale_ticket_ignored_direct
  dsimp only
  omega

/-! ### Theorem 3: Newer Error Never Blocks Valid Older Unapplied Ticket (`2:error → 1:granted`) -/

theorem error_on_newer_ticket_does_not_block_valid_older_unapplied_ticket
    (s : StoreLicenseState) (t_old t_new : Nat)
    (hOldFresh : t_old > s.appliedTicket) (hOrder : t_old < t_new) :
    let sFinal := runLicenseEvents s [⟨t_new, .networkOrComError⟩, ⟨t_old, .granted⟩]
    sFinal.status = .licensed ∧ sFinal.appliedTicket = t_old := by
  have _ := hOrder
  simp [runLicenseEvents, applyLicenseEvent, hOldFresh]

/-! ### Theorem 4: Post-Purchase Cache Sync Delay Grace Protection -/

theorem purchase_grace_protects_against_stale_not_entitled
    (s : StoreLicenseState) (t1 t2 : Nat)
    (h1 : t1 > s.appliedTicket) (h2 : t2 > t1) :
    let sFinal := runLicenseEvents s [⟨t1, .purchaseConfirmed⟩, ⟨t2, .notEntitled⟩]
    sFinal.status = .licensed ∧ sFinal.appliedTicket = t2 ∧ sFinal.purchaseGraceActive = true := by
  simp [runLicenseEvents, applyLicenseEvent, h1, h2]

/-! ## Part B: Sister App Key Sharing & Exact 4-Condition Nav Lock (`CryptDriveWindow.cs:1252`, `CryptDriveWindow.Vaults.cs:2944`) -/

/-- Exact 5 navigation tabs in `CryptDriveWindow`. -/
inductive NavPage where
  | vaults
  | account
  | general
  | updates
  | about
  deriving DecidableEq, Repr

structure SisterKeyState where
  ownClientConfigured   : Bool
  hasActiveSession      : Bool
  hasUnreadSession      : Bool := false
  hasRegisteredVaults   : Bool := false
  sisterClient          : Option Nat
  dismissedSisterClient : Option Nat
  isLicensed            : Bool
  deriving DecidableEq, Repr

inductive SisterKeyOp where
  | startupClose (allowCloseForExit : Bool)
  | startupDefer
  | startupAccept (verifiedOk : Bool)
  | activateFromSettings (verifiedOk : Bool)
  | updateSisterClient (newSister : Option Nat)
  deriving DecidableEq, Repr

/-- Exact C# `IsInitialSetupLocked` (`CryptDriveWindow.cs:1872`):
    `!GoogleAuth.HasClient && registry.Sessions.Count == 0 && !registry.AnyUnread && _settings.Vaults.Count == 0`. -/
def isInitialSetupLocked (s : SisterKeyState) : Bool :=
  !s.ownClientConfigured && !s.hasActiveSession && !s.hasUnreadSession && !s.hasRegisteredVaults

/-- Exact C# `IsSisterSetupDeferred`. -/
def isSisterSetupDeferred (s : SisterKeyState) : Bool :=
  match s.sisterClient, s.dismissedSisterClient with
  | some sid, some did => sid == did
  | _,        _        => false

/-- Exact C# `CryptDriveWindow.cs:1252` 4-condition navigation lock formula:
    `StoreLicense.IsLicensed && IsInitialSetupLocked && !IsSisterSetupDeferred && page != Page.Vaults`. -/
def isNavLocked (s : SisterKeyState) (page : NavPage) : Bool :=
  s.isLicensed && isInitialSetupLocked s && !isSisterSetupDeferred s && page != .vaults

/-- Whether startup should auto-show the sister-key import prompt. -/
def shouldAutoPrompt (s : SisterKeyState) : Bool :=
  match s.ownClientConfigured, s.sisterClient with
  | false, some sid => s.dismissedSisterClient != some sid
  | _,     _        => false

/-- Exact single-step transition (`CryptDriveWindow.Vaults.cs:2944`, `ActivateSisterClientAsync`).
    Verification failure or user cancel (`verifiedOk = false`) leaves state completely unchanged! -/
def stepSisterKey (s : SisterKeyState) (op : SisterKeyOp) : SisterKeyState :=
  match op with
  | .startupClose allowCloseForExit =>
      if allowCloseForExit then
        s
      else if !s.ownClientConfigured then
        { s with dismissedSisterClient := s.sisterClient }
      else
        s
  | .startupDefer =>
      if !s.ownClientConfigured then
        { s with dismissedSisterClient := s.sisterClient }
      else
        s
  | .startupAccept verifiedOk =>
      if verifiedOk && s.sisterClient.isSome then
        { s with ownClientConfigured := true, dismissedSisterClient := none }
      else
        s
  | .activateFromSettings verifiedOk =>
      if verifiedOk && s.sisterClient.isSome then
        { s with ownClientConfigured := true, dismissedSisterClient := none }
      else
        s
  | .updateSisterClient newSister =>
      { s with sisterClient := newSister }

/-! ### Theorem 5: Exact 4-Condition Nav Lock Guarantees (`A-08`) -/

theorem unlicensed_trial_all_nav_pages_open (s : SisterKeyState)
    (hTrial : s.isLicensed = false) :
    ∀ page : NavPage, isNavLocked s page = false := by
  intro page
  simp [isNavLocked, hTrial]

theorem vaults_tab_always_open (s : SisterKeyState) :
    isNavLocked s .vaults = false := by
  simp [isNavLocked]

theorem registered_vaults_or_unread_session_unlocks_all_nav (s : SisterKeyState)
    (hExisting : s.hasRegisteredVaults = true ∨ s.hasUnreadSession = true) :
    ∀ page : NavPage, isNavLocked s page = false := by
  intro page
  rcases hExisting with hVaults | hUnread
  · simp [isNavLocked, isInitialSetupLocked, hVaults]
  · simp [isNavLocked, isInitialSetupLocked, hUnread]

theorem licensed_initial_setup_locks_non_vaults_until_deferred (s : SisterKeyState) (sid : Nat)
    (hLic : s.isLicensed = true)
    (hUnconf : s.ownClientConfigured = false)
    (hNoSess : s.hasActiveSession = false)
    (hNoUnread : s.hasUnreadSession = false)
    (hNoVaults : s.hasRegisteredVaults = false)
    (hSister : s.sisterClient = some sid)
    (hNotDef : s.dismissedSisterClient ≠ some sid) :
    (∀ page : NavPage, page ≠ .vaults → isNavLocked s page = true) ∧
    (∀ page : NavPage, isNavLocked (stepSisterKey s .startupDefer) page = false) := by
  have hDefFalse : isSisterSetupDeferred s = false := by
    unfold isSisterSetupDeferred
    rw [hSister]
    cases hd : s.dismissedSisterClient with
    | none => rfl
    | some did =>
      have hNe : sid ≠ did := by
        intro heq; subst heq; exact hNotDef hd
      exact beq_false_of_ne hNe
  constructor
  · intro page hNeV
    have hPageBne : (page != .vaults) = true := by
      simp [bne, beq_false_of_ne hNeV]
    simp [isNavLocked, isInitialSetupLocked, hLic, hUnconf, hNoSess, hNoUnread, hNoVaults, hDefFalse, hPageBne]
  · intro page
    simp [stepSisterKey, isNavLocked, isSisterSetupDeferred, hUnconf, hSister]

/-! ### Theorem 6: Exit Non-Persistence & `activateFromSettings` Verification Gate (`A-09`) -/

theorem app_exit_never_persists_deferral (s : SisterKeyState) :
    (stepSisterKey s (.startupClose true)).dismissedSisterClient = s.dismissedSisterClient ∧
    stepSisterKey s (.startupClose true) = s := by
  simp [stepSisterKey]

theorem activate_from_settings_failed_preserves_state (s : SisterKeyState) :
    stepSisterKey s (.activateFromSettings false) = s ∧
    (stepSisterKey s (.activateFromSettings false)).ownClientConfigured = s.ownClientConfigured ∧
    (stepSisterKey s (.activateFromSettings false)).dismissedSisterClient = s.dismissedSisterClient := by
  simp [stepSisterKey]

theorem activate_from_settings_verified_iff (s : SisterKeyState) (verifiedOk : Bool) :
    (verifiedOk = true ∧ s.sisterClient.isSome = true →
      (stepSisterKey s (.activateFromSettings verifiedOk)).ownClientConfigured = true ∧
      (stepSisterKey s (.activateFromSettings verifiedOk)).dismissedSisterClient = none) ∧
    ((verifiedOk = false ∨ s.sisterClient = none) →
      stepSisterKey s (.activateFromSettings verifiedOk) = s) := by
  constructor
  · intro ⟨hv, hs⟩
    simp [stepSisterKey, hv, hs]
  · intro hFail
    rcases hFail with hv | hs
    · simp [stepSisterKey, hv]
    · simp [stepSisterKey, hs]

/-! ### Theorem 7: Unified "Later" Deferral & Settings Activation UX Contract -/

theorem deferral_ux_contract (s : SisterKeyState) (oldId newId : Nat)
    (hUnconf : s.ownClientConfigured = false)
    (hSister : s.sisterClient = some oldId) :
    let sDeferred := stepSisterKey s .startupDefer
    -- (1) Same sister key ID suppresses auto-prompt on next launch
    shouldAutoPrompt sDeferred = false ∧
    -- (2) All 5 navigation pages are unlocked after "Later" deferral
    (∀ page : NavPage, isNavLocked sDeferred page = false) ∧
    -- (3) Updating the sister app to a different key ID re-enables the prompt
    (newId ≠ oldId →
      shouldAutoPrompt (stepSisterKey sDeferred (.updateSisterClient (some newId))) = true) ∧
    -- (4) Failed/cancelled Settings activation leaves ownClientConfigured=false and deferral intact
    (stepSisterKey sDeferred (.activateFromSettings false)).ownClientConfigured = false ∧
    (stepSisterKey sDeferred (.activateFromSettings false)).dismissedSisterClient = some oldId ∧
    -- (5) Verified Settings activation configures own client key and clears deferral
    (stepSisterKey sDeferred (.activateFromSettings true)).ownClientConfigured = true ∧
    (stepSisterKey sDeferred (.activateFromSettings true)).dismissedSisterClient = none := by
  dsimp only
  have hDef : stepSisterKey s .startupDefer =
      { s with dismissedSisterClient := some oldId } := by
    simp [stepSisterKey, hUnconf, hSister]
  rw [hDef]
  refine ⟨?_, ?_, ?_, ?_, ?_, ?_, ?_⟩
  · simp [shouldAutoPrompt, hUnconf, hSister]
  · intro page
    simp [isNavLocked, isSisterSetupDeferred, hSister]
  · intro hNe
    have hBeq : (some oldId == some newId) = false := by
      simp [hNe.symm]
    simp [stepSisterKey, shouldAutoPrompt, hUnconf, bne, hBeq]
  · simp [stepSisterKey, hUnconf]
  · simp [stepSisterKey]
  · simp [stepSisterKey, hSister]
  · simp [stepSisterKey, hSister]

end AiFactory.Formal.LicenseAndSisterKeyContract
