/-!
# DriveNameCodecAndDeleteSafety — Bijective Filename Codec (Reserved Device Names + 44 Bidi/C1 Controls) & Safe Deletion

Formally proves:

- **Part A (`PlainDrive` `DriveNameCodec.cs` — Reserved Device Names, Quote Run-Length Parity & `‛uXXXX` Escape)**:
  1. `legacy_codec_unsafe_on_bidi_control` — Constructive counterexample showing the legacy codec
     leaves `U+200E` (LRM) unescaped (`isSafeName = false`).
  2. **Windows Reserved Device Names (`CON`, `PRN`, `AUX`, `NUL`, `CONIN$`, `CONOUT$`, `COM1..9`, `LPT1..9`,
     `COM¹..³`, `LPT¹..³`, bare or `stem.ext`) & Leading `Quote` Run-Length Parity**:
     - `toWin` prefixes a single leading `Quote` (`‛`) iff the body encoding is a reserved device name.
     - Literal leading `Quote`s double to an EVEN run `‛‛...`, so `"CON"` -> `"‛CON"`, `"‛CON"` -> `"‛‛CON"`,
       `"‛‛CON"` -> `"‛‛‛‛CON"` NEVER collide!
     - `toDrive` strips a leading `Quote` ONLY when followed by a non-`Quote` token forming a reserved device name.
  3. `toDrive_toWin` & `toWin_injective` — Exact left inverse and strict injectivity across ALL
     character-class sequences (including reserved device stems, Quote runs, `'u'`, hex digits,
     forbidden symbols, fullwidth targets, trailing dot/space, and all 44 invisible C1/Bidi controls).
  4. `toWin_isSafeName` — 100% total Windows filename safety (`isSafeName (toWin s) = true`):
     zero forbidden symbols, zero C0/DEL/C1/Bidi controls, zero trailing dot/space, AND zero
     unescaped Windows reserved device names!
  5. `conservative_extension` — For every input containing NO invisible C1/Bidi controls,
     `toWin s = toWinLegacy s` (100% backward compatibility with existing filenames!).

- **Part B (`PlainDrive` Unshown Google Docs / Shortcuts Folder Guard & ` (~<id>)` `fileId`-Bound Delete)**:
  6. `legacy_folder_delete_trashes_unshown_docs` vs `guarded_syncroot_delete_never_trashes_unshown`
     ("What the user cannot see — both `.googleDocUnshown` and `.googleShortcut` — is NEVER silently deleted").
  7. `path_based_batch_delete_skips_promoted_sibling` vs `id_bound_delete_exact` —
     Real ` (~<id>)` display disambiguation and `(fileId, parentId, versionToken)`-bound deletion.
-/

namespace AiFactory.Formal.DriveNameCodecAndDeleteSafety

/-! ## Part A: `DriveNameCodec` Character-Class Algebra, Reserved Device Names & 44 Invisible Controls -/

/-- Exact finite partition of Unicode scalar / stem classes relevant to `DriveNameCodec`:
    - `reservedStem k` (`Fin 28`: CON, PRN, AUX, NUL, CONIN$, CONOUT$, COM1..9, LPT1..9, COM¹..³, LPT¹..³)
      models a Windows reserved device name stem (always starts with an ASCII letter C/P/A/N/L,
      never Quote, never 'u', never a fullwidth/symbol target). -/
inductive CharClass where
  | plain (id : Nat)       -- Safe ordinary character (not quote, not target, not dot/space, not 'u'/hex)
  | reservedStem (k : Fin 28) -- Windows reserved device stem (e.g. k=0 is "CON")
  | letterU                -- Literal 'u' (can follow Quote in `‛uXXXX`)
  | hexDigit (d : Fin 16)  -- Literal hex digit '0'-'9', 'A'-'F'
  | asciiDot               -- '.' (unsafe at last position; also separates stem.ext for reserved names)
  | asciiSpace             -- ' ' (unsafe at last position)
  | forbidden (k : Fin 10) -- 9 Windows forbidden symbols (\ / : * ? " < > |) + DEL/C0 mapped 1:1
  | quote                  -- Escape marker U+201B '‛'
  | targetEverywhere (k : Fin 10) -- Fullwidth/symbol target of `forbidden k`
  | targetDot              -- U+FF0E '．' (target of trailing '.')
  | targetSpace            -- U+2420 '␠' (target of trailing ' ')
  | bidiC1 (idx : Fin 44)  -- Exact 44 invisible C1/Bidi control characters (incl. U+200E LRM)
  deriving DecidableEq, Repr

/-- Exact index for U+200E (LEFT-TO-RIGHT MARK) inside the 44 invisible control class. -/
def lrmChar : CharClass := .bidiC1 ⟨0, by decide⟩

/-- Exact index for Windows reserved device name `"CON"`. -/
def conStem : CharClass := .reservedStem ⟨0, by decide⟩

/-- Encode `idx : Fin 44` into 2 deterministic hex digits `(hi, lo) : Fin 16 × Fin 16`. -/
def encodeBidiHex (idx : Fin 44) : Fin 16 × Fin 16 :=
  (⟨idx.val / 16, by omega⟩, ⟨idx.val % 16, Nat.mod_lt _ (by decide)⟩)

def decodeBidiHex (hi lo : Fin 16) : Option (Fin 44) :=
  let v := hi.val * 16 + lo.val
  if h : v < 44 then some ⟨v, h⟩ else none

theorem decode_encodeBidiHex (idx : Fin 44) :
    let (hi, lo) := encodeBidiHex idx
    decodeBidiHex hi lo = some idx := by
  rcases idx with ⟨v, hv⟩
  unfold encodeBidiHex decodeBidiHex
  have hEq : v / 16 * 16 + v % 16 = v := by
    have := Nat.div_add_mod v 16
    omega
  simp [hEq, hv]

/-- Exact Windows reserved device name predicate matching `DriveNameCodec.IsReservedDeviceName`:
    a bare reserved stem (`CON`) or a reserved stem before the first ASCII dot (`CON.txt`). -/
def isReservedEncoded : List CharClass → Bool
  | [.reservedStem _]                  => true
  | .reservedStem _ :: .asciiDot :: _  => true
  | _                                  => false

/-- Safety predicate for a single character at non-final position. -/
def isSafeInteriorChar : CharClass → Bool
  | .forbidden _ => false
  | .bidiC1 _    => false
  | _            => true

/-- Safety predicate for a single character at the final position of a Windows filename. -/
def isSafeLastChar : CharClass → Bool
  | .forbidden _ => false
  | .bidiC1 _    => false
  | .asciiDot    => false
  | .asciiSpace  => false
  | _            => true

def isSafeChars : List CharClass → Bool
  | []        => false
  | [c]       => isSafeLastChar c
  | c :: rest => isSafeInteriorChar c && isSafeChars rest

/-- Complete Windows filename safety predicate: non-empty, all interior/last chars safe,
    AND NOT an unescaped Windows reserved device name (`!isReservedEncoded`). -/
def isSafeName (w : List CharClass) : Bool :=
  isSafeChars w && !isReservedEncoded w

/-- Encode a single character under the LEGACY codec (does NOT escape `bidiC1` controls!). -/
def encodeCharLegacy (isLast : Bool) : CharClass → List CharClass
  | .forbidden k        => [.targetEverywhere k]
  | .quote              => [.quote, .quote]
  | .targetEverywhere k => [.quote, .targetEverywhere k]
  | .asciiDot           => if isLast then [.targetDot] else [.asciiDot]
  | .asciiSpace         => if isLast then [.targetSpace] else [.asciiSpace]
  | .targetDot          => if isLast then [.quote, .targetDot] else [.targetDot]
  | .targetSpace        => if isLast then [.quote, .targetSpace] else [.targetSpace]
  | .bidiC1 idx         => [.bidiC1 idx] -- BUG: left raw in legacy codec!
  | other               => [other]

def encodeBodyLegacy : List CharClass → List CharClass
  | []        => []
  | [c]       => encodeCharLegacy true c
  | c :: rest => encodeCharLegacy false c ++ encodeBodyLegacy rest

def toWinLegacy (s : List CharClass) : List CharClass :=
  let encoded := encodeBodyLegacy s
  if isReservedEncoded encoded then .quote :: encoded else encoded

/-- Encode a single character under the NEW codec: adds `‛u<hi><lo>` escape for all 44
    invisible C1/Bidi controls. -/
def encodeCharNew (isLast : Bool) : CharClass → List CharClass
  | .bidiC1 idx =>
      let (hi, lo) := encodeBidiHex idx
      [.quote, .letterU, .hexDigit hi, .hexDigit lo]
  | other => encodeCharLegacy isLast other

def encodeBodyNew : List CharClass → List CharClass
  | []        => []
  | [c]       => encodeCharNew true c
  | c :: rest => encodeCharNew false c ++ encodeBodyNew rest

/-- Exact 1:1 `DriveNameCodec.ToWindowsName` (body encoding + single leading `Quote` for
    Windows reserved device names). -/
def toWin (s : List CharClass) : List CharClass :=
  let encoded := encodeBodyNew s
  if isReservedEncoded encoded then .quote :: encoded else encoded

/-- Exact body decoder `decodeBody` for the NEW codec. -/
def decodeBody : List CharClass → List CharClass
  | [] => []
  | .quote :: .quote :: rest =>
      .quote :: decodeBody rest
  | .quote :: .targetEverywhere k :: rest =>
      .targetEverywhere k :: decodeBody rest
  | .quote :: .letterU :: .hexDigit hi :: .hexDigit lo :: rest =>
      match decodeBidiHex hi lo with
      | some idx => .bidiC1 idx :: decodeBody rest
      | none     => .quote :: decodeBody (.letterU :: .hexDigit hi :: .hexDigit lo :: rest)
  | [.quote, .targetDot] => [.targetDot]
  | [.quote, .targetSpace] => [.targetSpace]
  | [.targetDot] => [.asciiDot]
  | [.targetSpace] => [.asciiSpace]
  | .targetEverywhere k :: rest =>
      .forbidden k :: decodeBody rest
  | c :: rest =>
      c :: decodeBody rest

/-- Exact 1:1 `DriveNameCodec.ToDriveName`: strips a single leading `Quote` ONLY when followed
    by a non-`Quote` character and the remainder is a reserved device name (literal leading
    `Quote`s encode to an even run `‛‛...`, so they never match `c != .quote`). -/
def toDrive (w : List CharClass) : List CharClass :=
  match w with
  | .quote :: c :: rest =>
      if c != .quote && isReservedEncoded (c :: rest) then
        decodeBody (c :: rest)
      else
        decodeBody w
  | _ =>
      decodeBody w

/-! ### Executable `#guard` Non-Collision Checks: `"CON"` vs `"‛CON"` vs `"‛‛CON"` -/

#guard toWin [conStem] == [.quote, conStem]
#guard toWin [.quote, conStem] == [.quote, .quote, conStem]
#guard toWin [.quote, .quote, conStem] == [.quote, .quote, .quote, .quote, conStem]
#guard toWin [conStem] != toWin [.quote, conStem]
#guard toWin [.quote, conStem] != toWin [.quote, .quote, conStem]
#guard toWin [conStem] != toWin [.quote, .quote, conStem]
#guard toDrive (toWin [conStem]) == [conStem]
#guard toDrive (toWin [.quote, conStem]) == [.quote, conStem]
#guard toDrive (toWin [.quote, .quote, conStem]) == [.quote, .quote, conStem]
#guard isSafeName [conStem] == false
#guard isSafeName (toWin [conStem]) == true
#guard isSafeName (toWin [conStem, .asciiDot, .plain 1]) == true
#guard toDrive (toWin [conStem, .asciiDot, .plain 1]) == [conStem, .asciiDot, .plain 1]

/-! ### Theorem 1: Legacy Codec Counterexample on `U+200E` (LRM) -/

theorem legacy_codec_unsafe_on_bidi_control :
    let input : List CharClass := [.plain 1, lrmChar, .plain 2]
    isSafeName (toWinLegacy input) = false ∧
    isSafeName (toWin input) = true := by
  decide

/-! ### Theorem 2 & 3: Exact Left Inverse & Injectivity of `toWin` (Including Reserved Names & Quote Parity) -/

private theorem encodeBodyNew_ne_nil {xs : List CharClass} (h : xs ≠ []) : encodeBodyNew xs ≠ [] := by
  cases xs with
  | nil => exact absurd rfl h
  | cons c rest =>
    cases rest with
    | nil => cases c <;> simp [encodeBodyNew, encodeCharNew, encodeCharLegacy]
    | cons c2 rest2 => cases c <;> simp [encodeBodyNew, encodeCharNew, encodeCharLegacy]

private theorem decodeBody_encodeBodyNew (s : List CharClass) :
    decodeBody (encodeBodyNew s) = s := by
  induction s with
  | nil => rfl
  | cons c rest ih =>
    cases rest with
    | nil =>
      cases c with
      | bidiC1 idx =>
        have hDec := decode_encodeBidiHex idx
        dsimp only [encodeBodyNew, encodeCharNew]
        rcases hPair : encodeBidiHex idx with ⟨hi, lo⟩
        rw [hPair] at hDec
        simp [decodeBody, hDec]
      | plain id => rfl
      | reservedStem k => rfl
      | letterU => rfl
      | hexDigit d => rfl
      | asciiDot => rfl
      | asciiSpace => rfl
      | forbidden k => rfl
      | quote => rfl
      | targetEverywhere k => rfl
      | targetDot => rfl
      | targetSpace => rfl
    | cons c2 rest2 =>
      have hTailNe : encodeBodyNew (c2 :: rest2) ≠ [] := encodeBodyNew_ne_nil (by simp)
      cases hTail : encodeBodyNew (c2 :: rest2) with
      | nil => exact absurd hTail hTailNe
      | cons t ts =>
        have ih' : decodeBody (t :: ts) = c2 :: rest2 := by rw [← hTail]; exact ih
        cases c with
        | bidiC1 idx =>
          have hDec := decode_encodeBidiHex idx
          dsimp only [encodeBodyNew, encodeCharNew]
          rcases hPair : encodeBidiHex idx with ⟨hi, lo⟩
          rw [hPair] at hDec
          simp [hTail, decodeBody, hDec, ih']
        | plain id => simp [encodeBodyNew, encodeCharNew, encodeCharLegacy, hTail, decodeBody, ih']
        | reservedStem k => simp [encodeBodyNew, encodeCharNew, encodeCharLegacy, hTail, decodeBody, ih']
        | letterU => simp [encodeBodyNew, encodeCharNew, encodeCharLegacy, hTail, decodeBody, ih']
        | hexDigit d => simp [encodeBodyNew, encodeCharNew, encodeCharLegacy, hTail, decodeBody, ih']
        | asciiDot => simp [encodeBodyNew, encodeCharNew, encodeCharLegacy, hTail, decodeBody, ih']
        | asciiSpace => simp [encodeBodyNew, encodeCharNew, encodeCharLegacy, hTail, decodeBody, ih']
        | forbidden k => simp [encodeBodyNew, encodeCharNew, encodeCharLegacy, hTail, decodeBody, ih']
        | quote => simp [encodeBodyNew, encodeCharNew, encodeCharLegacy, hTail, decodeBody, ih']
        | targetEverywhere k => simp [encodeBodyNew, encodeCharNew, encodeCharLegacy, hTail, decodeBody, ih']
        | targetDot => simp [encodeBodyNew, encodeCharNew, encodeCharLegacy, hTail, decodeBody, ih']
        | targetSpace => simp [encodeBodyNew, encodeCharNew, encodeCharLegacy, hTail, decodeBody, ih']

/-- Key parity lemma: `encodeBodyNew s` NEVER starts with `[.quote, c, ...]` where `c ≠ .quote`
    and `isReservedEncoded (c :: rest) = true` (because every `Quote` emitted by `encodeBodyNew`
    is followed strictly by `.quote`, `.targetEverywhere _`, `.targetDot`, `.targetSpace`, or `.letterU`!). -/
private theorem encodeBodyNew_never_quote_reserved (s : List CharClass) (c : CharClass) (rest : List CharClass)
    (hEq : encodeBodyNew s = .quote :: c :: rest) :
    (c != .quote && isReservedEncoded (c :: rest)) = false := by
  cases s with
  | nil => simp [encodeBodyNew] at hEq
  | cons x xs =>
    cases xs with
    | nil =>
      cases x with
      | bidiC1 idx =>
        dsimp only [encodeBodyNew, encodeCharNew] at hEq
        rcases encodeBidiHex idx with ⟨hi, lo⟩
        simp only [List.cons.injEq] at hEq
        rcases hEq with ⟨_, rfl, rfl⟩
        rfl
      | quote =>
        simp [encodeBodyNew, encodeCharNew, encodeCharLegacy] at hEq
        rcases hEq with ⟨rfl, rfl⟩; rfl
      | targetEverywhere k =>
        simp [encodeBodyNew, encodeCharNew, encodeCharLegacy] at hEq
        rcases hEq with ⟨rfl, rfl⟩; rfl
      | targetDot =>
        simp [encodeBodyNew, encodeCharNew, encodeCharLegacy] at hEq
        rcases hEq with ⟨rfl, rfl⟩; rfl
      | targetSpace =>
        simp [encodeBodyNew, encodeCharNew, encodeCharLegacy] at hEq
        rcases hEq with ⟨rfl, rfl⟩; rfl
      | plain _ | reservedStem _ | letterU | hexDigit _ | asciiDot | asciiSpace | forbidden _ =>
        simp [encodeBodyNew, encodeCharNew, encodeCharLegacy] at hEq
    | cons x2 xs2 =>
      cases x with
      | bidiC1 idx =>
        dsimp only [encodeBodyNew, encodeCharNew] at hEq
        rcases encodeBidiHex idx with ⟨hi, lo⟩
        simp only [List.cons_append, List.cons.injEq] at hEq
        rcases hEq with ⟨_, rfl, rfl⟩
        rfl
      | quote =>
        simp [encodeBodyNew, encodeCharNew, encodeCharLegacy] at hEq
        rcases hEq with ⟨rfl, rfl⟩; rfl
      | targetEverywhere k =>
        simp [encodeBodyNew, encodeCharNew, encodeCharLegacy] at hEq
        rcases hEq with ⟨rfl, rfl⟩; rfl
      | plain _ | reservedStem _ | letterU | hexDigit _ | asciiDot | asciiSpace | forbidden _ | targetDot | targetSpace =>
        simp [encodeBodyNew, encodeCharNew, encodeCharLegacy] at hEq

theorem toDrive_toWin (s : List CharClass) : toDrive (toWin s) = s := by
  unfold toWin
  dsimp only
  cases hRes : isReservedEncoded (encodeBodyNew s) with
  | true =>
    simp only [↓reduceIte]
    cases hEnc : encodeBodyNew s with
    | nil =>
      rw [hEnc] at hRes
      simp [isReservedEncoded] at hRes
    | cons c rest =>
      rw [hEnc] at hRes
      have hNotQ : (c != .quote) = true := by
        cases c <;> simp [isReservedEncoded] at hRes ⊢
      unfold toDrive
      simp only [hNotQ, hRes, Bool.and_self, ↓reduceIte]
      rw [← hEnc]
      exact decodeBody_encodeBodyNew s
  | false =>
    simp only [Bool.false_eq_true, ↓reduceIte]
    cases hEnc : encodeBodyNew s with
    | nil =>
      simp only [toDrive]
      rw [← hEnc]
      exact decodeBody_encodeBodyNew s
    | cons c rest =>
      cases c with
      | quote =>
        cases rest with
        | nil =>
          simp only [toDrive]
          rw [← hEnc]
          exact decodeBody_encodeBodyNew s
        | cons c2 rest2 =>
          have hNoStrip := encodeBodyNew_never_quote_reserved s c2 rest2 hEnc
          simp only [toDrive, hNoStrip, Bool.false_eq_true, ↓reduceIte]
          rw [← hEnc]
          exact decodeBody_encodeBodyNew s
      | _ =>
        simp only [toDrive]
        rw [← hEnc]
        exact decodeBody_encodeBodyNew s

theorem toWin_injective {s₁ s₂ : List CharClass} (h : toWin s₁ = toWin s₂) : s₁ = s₂ := by
  have h1 := toDrive_toWin s₁
  have h2 := toDrive_toWin s₂
  rw [h] at h1
  exact h1.symm.trans h2

/-! ### Theorem 4: 100% Total Windows Filename Safety (`toWin_isSafeName`) -/

private theorem isSafeChars_append (xs ys : List CharClass)
    (hXs : ∀ c ∈ xs, isSafeInteriorChar c = true)
    (hYs : isSafeChars ys = true) :
    isSafeChars (xs ++ ys) = true := by
  induction xs with
  | nil => exact hYs
  | cons a rest ih =>
    have ha : isSafeInteriorChar a = true := hXs a (by simp)
    have hRest : isSafeChars (rest ++ ys) = true := ih (fun c hc => hXs c (by simp [hc]))
    cases hTail : rest ++ ys with
    | nil =>
      rw [hTail] at hRest
      simp [isSafeChars] at hRest
    | cons b bs =>
      rw [hTail] at hRest
      rw [List.cons_append, hTail]
      simp [isSafeChars, ha, hRest]

private theorem encodeBodyNew_isSafeChars (s : List CharClass) (hNe : s ≠ []) :
    isSafeChars (encodeBodyNew s) = true := by
  induction s with
  | nil => exact absurd rfl hNe
  | cons c rest ih =>
    cases rest with
    | nil =>
      cases c <;> simp [encodeBodyNew, encodeCharNew, encodeCharLegacy, isSafeChars, isSafeInteriorChar, isSafeLastChar]
    | cons c2 rest2 =>
      have hTailSafe : isSafeChars (encodeBodyNew (c2 :: rest2)) = true := ih (by simp)
      simp only [encodeBodyNew]
      apply isSafeChars_append _ _ _ hTailSafe
      cases c with
      | bidiC1 idx =>
        dsimp only [encodeCharNew]
        rcases encodeBidiHex idx with ⟨hi, lo⟩
        intro x hx
        simp at hx
        rcases hx with rfl | rfl | rfl | rfl <;> rfl
      | plain _ => intro x hx; simp [encodeCharNew, encodeCharLegacy] at hx; subst hx; rfl
      | reservedStem _ => intro x hx; simp [encodeCharNew, encodeCharLegacy] at hx; subst hx; rfl
      | letterU => intro x hx; simp [encodeCharNew, encodeCharLegacy] at hx; subst hx; rfl
      | hexDigit _ => intro x hx; simp [encodeCharNew, encodeCharLegacy] at hx; subst hx; rfl
      | asciiDot => intro x hx; simp [encodeCharNew, encodeCharLegacy] at hx; subst hx; rfl
      | asciiSpace => intro x hx; simp [encodeCharNew, encodeCharLegacy] at hx; subst hx; rfl
      | forbidden _ => intro x hx; simp [encodeCharNew, encodeCharLegacy] at hx; subst hx; rfl
      | quote => intro x hx; simp [encodeCharNew, encodeCharLegacy] at hx; rcases hx with rfl | rfl <;> rfl
      | targetEverywhere _ => intro x hx; simp [encodeCharNew, encodeCharLegacy] at hx; rcases hx with rfl | rfl <;> rfl
      | targetDot => intro x hx; simp [encodeCharNew, encodeCharLegacy] at hx; subst hx; rfl
      | targetSpace => intro x hx; simp [encodeCharNew, encodeCharLegacy] at hx; subst hx; rfl

theorem toWin_isSafeName (s : List CharClass) (hNe : s ≠ []) :
    isSafeName (toWin s) = true := by
  have hBodySafe := encodeBodyNew_isSafeChars s hNe
  unfold isSafeName toWin
  dsimp only
  cases hRes : isReservedEncoded (encodeBodyNew s) with
  | false =>
    simp [hBodySafe, hRes]
  | true =>
    simp only [↓reduceIte]
    have hQuoteSafe : isSafeChars (.quote :: encodeBodyNew s) = true := by
      cases hEnc : encodeBodyNew s with
      | nil =>
        rw [hEnc] at hBodySafe
        simp [isSafeChars] at hBodySafe
      | cons c rest =>
        rw [hEnc] at hBodySafe
        simp [isSafeChars, isSafeInteriorChar, hBodySafe]
    simp [hQuoteSafe, isReservedEncoded]

/-! ### Theorem 5: 100% Backward Compatibility (`conservative_extension`) -/

def hasNoBidiC1 (s : List CharClass) : Prop :=
  ∀ c ∈ s, ∀ idx, c ≠ .bidiC1 idx

private theorem encodeBodyNew_eq_legacy (s : List CharClass) (hNoBidi : hasNoBidiC1 s) :
    encodeBodyNew s = encodeBodyLegacy s := by
  induction s with
  | nil => rfl
  | cons c rest ih =>
    have hHead : ∀ idx, c ≠ .bidiC1 idx := hNoBidi c (by simp)
    have hTail : hasNoBidiC1 rest := fun x hx => hNoBidi x (by simp [hx])
    cases rest with
    | nil =>
      cases c with
      | bidiC1 idx => exact absurd rfl (hHead idx)
      | _ => rfl
    | cons c2 rest2 =>
      have hRec := ih hTail
      cases c with
      | bidiC1 idx => exact absurd rfl (hHead idx)
      | _ => simp [encodeBodyNew, encodeBodyLegacy, encodeCharNew, hRec]

theorem conservative_extension (s : List CharClass) (hNoBidi : hasNoBidiC1 s) :
    toWin s = toWinLegacy s := by
  unfold toWin toWinLegacy
  rw [encodeBodyNew_eq_legacy s hNoBidi]

/-! ## Part B: Unshown Google Docs / Shortcuts Folder Guard & ` (~<id>)` `fileId`-Bound Delete -/

abbrev DriveFileId := Nat
abbrev DriveParentId := Nat
abbrev VersionToken := Nat

inductive DriveItemKind where
  | normalFile
  | googleDocUnshown   -- Native Google Docs/Sheets/Slides not materialized as a visible file
  | googleShortcut     -- Google Drive shortcut (`application/vnd.google-apps.shortcut`) hidden from sync root
  | subFolder
  deriving DecidableEq, Repr

structure DriveEntry where
  fileId       : DriveFileId
  parentId     : DriveParentId
  name         : String
  versionToken : VersionToken
  kind         : DriveItemKind
  deriving DecidableEq, Repr

/-- Whether a remote item is hidden from the user's sync root view (`.googleDocUnshown` or `.googleShortcut`). -/
def isUnshownKind : DriveItemKind → Bool
  | .googleDocUnshown => true
  | .googleShortcut   => true
  | _                 => false

/-- Whether a remote folder subtree contains any item hidden from the user's sync root view. -/
def hasUnshownItems (entries : List DriveEntry) : Bool :=
  entries.any (fun e => isUnshownKind e.kind)

/-- Legacy SyncRoot folder deletion: trashes the entire remote folder regardless of hidden items. -/
def legacySyncRootFolderDelete (folderEntries : List DriveEntry) : List DriveFileId :=
  folderEntries.map DriveEntry.fileId

/-- Guarded SyncRoot folder deletion: refuses to trash a folder containing unshown Google Docs
    or Google Shortcuts ("What you cannot see is NEVER silently deleted"). -/
def guardedSyncRootFolderDelete (folderEntries : List DriveEntry) : Option (List DriveFileId) :=
  if hasUnshownItems folderEntries then none
  else some (folderEntries.map DriveEntry.fileId)

theorem legacy_folder_delete_trashes_unshown_docs :
    let doc : DriveEntry :=
      { fileId := 77, parentId := 1, name := "Budget", versionToken := 1, kind := .googleDocUnshown }
    let sc : DriveEntry :=
      { fileId := 88, parentId := 1, name := "Link", versionToken := 1, kind := .googleShortcut }
    let folderDoc : List DriveEntry :=
      [ { fileId := 10, parentId := 1, name := "a.txt", versionToken := 1, kind := .normalFile }, doc ]
    let folderSc : List DriveEntry :=
      [ { fileId := 10, parentId := 1, name := "a.txt", versionToken := 1, kind := .normalFile }, sc ]
    77 ∈ legacySyncRootFolderDelete folderDoc ∧
    guardedSyncRootFolderDelete folderDoc = none ∧
    88 ∈ legacySyncRootFolderDelete folderSc ∧
    guardedSyncRootFolderDelete folderSc = none := by
  decide

/-- **Zero Hidden-Item Deletion Theorem**:
    If `guardedSyncRootFolderDelete` executes and deletes `deleted`, then ZERO `.googleDocUnshown`
    and ZERO `.googleShortcut` entries were present in the folder. -/
theorem guarded_syncroot_delete_never_trashes_unshown
    (folderEntries : List DriveEntry) (deleted : List DriveFileId)
    (hExec : guardedSyncRootFolderDelete folderEntries = some deleted) :
    ∀ e ∈ folderEntries, e.kind ≠ .googleDocUnshown ∧ e.kind ≠ .googleShortcut := by
  unfold guardedSyncRootFolderDelete at hExec
  cases hHas : hasUnshownItems folderEntries with
  | true => simp [hHas] at hExec
  | false =>
    intro e he
    constructor
    · intro hKind
      have hTrue : hasUnshownItems folderEntries = true :=
        List.any_eq_true.mpr ⟨e, he, by simp [isUnshownKind, hKind]⟩
      rw [hTrue] at hHas
      exact Bool.noConfusion hHas
    · intro hKind
      have hTrue : hasUnshownItems folderEntries = true :=
        List.any_eq_true.mpr ⟨e, he, by simp [isUnshownKind, hKind]⟩
      rw [hTrue] at hHas
      exact Bool.noConfusion hHas

/-! ### Duplicate-Name Sibling Batch Delete: Legacy Positional Promotion Bug vs ` (~<id>)` `fileId`-Bound Delete -/

/-- Legacy naive positional display name (`"dup.txt"`, `"dup.txt (2)"`, `"dup.txt (3)"`):
    shifts dynamically when an earlier sibling is deleted! -/
def legacyPositionalDisplayName (base : String) (idx : Nat) : String :=
  if idx = 0 then base else s!"{base} ({idx + 1})"

/-- Real `DriveNameCodec` duplicate-name format: `"<base> (~<id>)"` bound to immutable `fileId`. -/
def disambiguatedDisplayName (base : String) (id : DriveFileId) (isDuplicate : Bool) : String :=
  if isDuplicate then s!"{base} (~{id})" else base

/-- Build dynamic positional display-name list (legacy buggy path-lookup model). -/
def assignLegacyDisplayNames (entries : List DriveEntry) : List (String × DriveEntry) :=
  entries.zipIdx.map (fun (e, idx) => (legacyPositionalDisplayName e.name idx, e))

/-- Path-based single delete: removes the first entry whose CURRENT dynamic display name matches. -/
def pathDeleteOnce (entries : List DriveEntry) (targetDisplay : String) : List DriveEntry :=
  match (assignLegacyDisplayNames entries).find? (fun p => p.1 == targetDisplay) with
  | none => entries
  | some (_, victim) => entries.filter (fun e => e.fileId != victim.fileId)

def pathBatchDelete (entries : List DriveEntry) (displayNames : List String) : List DriveEntry :=
  displayNames.foldl pathDeleteOnce entries

/-- `fileId + parentId + versionToken`-bound deletion receipt. -/
structure DeleteBinding where
  fileId       : DriveFileId
  parentId     : DriveParentId
  versionToken : VersionToken
  deriving DecidableEq, Repr

def entryMatchesBinding (e : DriveEntry) (b : DeleteBinding) : Bool :=
  e.fileId == b.fileId && e.parentId == b.parentId && e.versionToken == b.versionToken

def idBoundDelete (entries : List DriveEntry) (bindings : List DeleteBinding) : List DriveEntry :=
  entries.filter (fun e => !bindings.any (entryMatchesBinding e))

/-- **Duplicate-Name Promotion Counterexample**:
    Given 3 duplicate siblings `[A(id=1), B(id=2), C(id=3)]` under positional naming,
    deleting `["dup.txt", "dup.txt (2)", "dup.txt (3)"]` by path promotes `B` and leaves `B` behind! -/
theorem path_based_batch_delete_skips_promoted_sibling :
    let eA : DriveEntry := { fileId := 1, parentId := 9, name := "dup.txt", versionToken := 1, kind := .normalFile }
    let eB : DriveEntry := { fileId := 2, parentId := 9, name := "dup.txt", versionToken := 1, kind := .normalFile }
    let eC : DriveEntry := { fileId := 3, parentId := 9, name := "dup.txt", versionToken := 1, kind := .normalFile }
    let folder := [eA, eB, eC]
    let remaining := pathBatchDelete folder ["dup.txt", "dup.txt (2)", "dup.txt (3)"]
    eB ∈ remaining ∧
    disambiguatedDisplayName "dup.txt" 2 true = "dup.txt (~2)" := by
  decide

/-- **`fileId + parentId + versionToken` Exact Deletion Theorem**:
    An entry survives `idBoundDelete entries bindings` IF AND ONLY IF it was in `entries` and
    does NOT match any `(fileId, parentId, versionToken)` binding. -/
theorem id_bound_delete_exact (entries : List DriveEntry) (bindings : List DeleteBinding)
    (e : DriveEntry) :
    e ∈ idBoundDelete entries bindings ↔
      e ∈ entries ∧ ∀ b ∈ bindings,
        ¬ (e.fileId = b.fileId ∧ e.parentId = b.parentId ∧ e.versionToken = b.versionToken) := by
  unfold idBoundDelete
  rw [List.mem_filter]
  constructor
  · intro ⟨hMem, hNotAny⟩
    refine ⟨hMem, ?_⟩
    intro b hb ⟨hf, hp, hv⟩
    have hAny : bindings.any (entryMatchesBinding e) = true :=
      List.any_eq_true.mpr ⟨b, hb, by simp [entryMatchesBinding, hf, hp, hv]⟩
    simp [hAny] at hNotAny
  · intro ⟨hMem, hNoMatch⟩
    refine ⟨hMem, ?_⟩
    cases hAny : bindings.any (entryMatchesBinding e) with
    | false => rfl
    | true =>
      exfalso
      obtain ⟨b, hb, hEq⟩ := List.any_eq_true.mp hAny
      simp only [entryMatchesBinding, Bool.and_eq_true, beq_iff_eq] at hEq
      exact hNoMatch b hb ⟨hEq.1.1, hEq.1.2, hEq.2⟩

end AiFactory.Formal.DriveNameCodecAndDeleteSafety
