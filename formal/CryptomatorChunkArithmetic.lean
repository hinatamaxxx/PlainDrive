/-!
# CryptomatorChunkArithmetic — Cryptomator Vault Format 8 Exact Size Bijection & Range Minimality

Formally verifies `CryptomatorFormat.cs` (Vault Format 8, SIV_GCM cipher combo):
- Constants: `headerSize = 68` (`12 + 8 + 32 + 16`), `payloadChunkSize = 32768`,
  `chunkOverhead = 28` (`12 + 16`), `sealedChunkSize = 32796`.
- Proves:
  1. `decode_encode` & `encode_decode` — Exact bijection between plaintext sizes `Nat` and valid
     ciphertext sizes.
  2. `valid_iff_in_image` — `validCiphertextSize c ↔ ∃ p, encodePlaintextSize p = c`.
  3. `encode_strictMono` — Strict monotonicity (`p₁ < p₂ → encodePlaintextSize p₁ < encodePlaintextSize p₂`).
  4. `chunk_boundary_jump` — Crossing any 32 KiB chunk boundary adds exactly 29 ciphertext bytes
     (1 payload byte + 28-byte chunk nonce/tag overhead).
  5. `impossible_ciphertext_gap` — For every `k` and `1 ≤ r ≤ 28`, `68 + k * 32796 + r` is an
     impossible ciphertext file size (`decodeCiphertextSize = none`).
  6. `ciphertextRange_bounds` & `chunk_intersects_range_iff` — Range Read byte bounds are always
     in-range (`fromByte ≤ toByte ≤ encodePlaintextSize p`) and fetch the EXACT minimal set of
     chunks intersecting `[offset, offset + count)` (zero over-fetch, zero under-fetch).
-/

namespace AiFactory.Formal.CryptomatorChunkArithmetic

/-- 12-byte header nonce + 8 reserved bytes + 32-byte content key + 16-byte GCM tag. -/
def headerSize : Nat := 68

/-- Maximum plaintext payload bytes per Cryptomator chunk (32 KiB). -/
def payloadChunkSize : Nat := 32768

/-- Per-chunk overhead: 12-byte chunk nonce + 16-byte GCM tag. -/
def chunkOverhead : Nat := 28

/-- Maximum sealed chunk size on disk/cloud (`32768 + 28 = 32796`). -/
def sealedChunkSize : Nat := payloadChunkSize + chunkOverhead

/-- Number of chunks `⌈p / 32768⌉` required to store `p` plaintext bytes (`0` when `p = 0`). -/
def chunkCount (p : Nat) : Nat :=
  if p = 0 then 0 else (p - 1) / payloadChunkSize + 1

/-- Exact Cryptomator Format 8 ciphertext size `C(p) = 68 + p + 28 * ⌈p / 32768⌉`. -/
def encodePlaintextSize (p : Nat) : Nat :=
  headerSize + p + chunkOverhead * chunkCount p

/-- Partial inverse mapping a ciphertext byte length back to its plaintext byte length,
    or `none` if the ciphertext size is structurally impossible. -/
def decodeCiphertextSize (c : Nat) : Option Nat :=
  if c < headerSize then
    none
  else
    let payload := c - headerSize
    let fullChunks := payload / sealedChunkSize
    let rem := payload % sealedChunkSize
    if rem = 0 then
      some (fullChunks * payloadChunkSize)
    else if rem ≤ chunkOverhead then
      none
    else
      some (fullChunks * payloadChunkSize + (rem - chunkOverhead))

/-- Predicate asserting that `c` is a valid Cryptomator Format 8 ciphertext file size. -/
def validCiphertextSize (c : Nat) : Prop :=
  (decodeCiphertextSize c).isSome = true

/-- Byte offset where chunk `chunk` starts in the ciphertext file. -/
def chunkStart (chunk : Nat) : Nat :=
  headerSize + chunk * sealedChunkSize

/-- Result of `CryptomatorFormat.CiphertextRange(offset, count, ciphertextSize)`. -/
structure CiphertextRangeResult where
  fromByte   : Nat
  toByte     : Nat
  firstChunk : Nat
  lastChunk  : Nat
  deriving DecidableEq, Repr

/-- Exact model of `CryptomatorFormat.CiphertextRange` for plaintext size `p`. -/
def ciphertextRange (p offset count : Nat) : CiphertextRangeResult :=
  let cSize := encodePlaintextSize p
  let first := offset / payloadChunkSize
  let effCount := max 1 count
  let last := (offset + effCount - 1) / payloadChunkSize
  { fromByte   := chunkStart first
    toByte     := min cSize (chunkStart (last + 1))
    firstChunk := first
    lastChunk  := last }

/-! ### Helper Arithmetic Lemmas -/

private theorem div_mod_add_mul (q r d : Nat) (hr : r < d) :
    (q * d + r) / d = q ∧ (q * d + r) % d = r := by
  have hd : 0 < d := Nat.zero_lt_of_lt hr
  constructor
  · rw [Nat.add_comm, Nat.add_mul_div_right _ _ hd, Nat.div_eq_of_lt hr, Nat.zero_add]
  · rw [Nat.add_comm, Nat.add_mul_mod_self_right, Nat.mod_eq_of_lt hr]

theorem encodePlaintextSize_eq_split (p : Nat) :
    encodePlaintextSize p =
      headerSize + (p / payloadChunkSize) * sealedChunkSize +
        (if p % payloadChunkSize = 0 then 0 else p % payloadChunkSize + chunkOverhead) := by
  unfold encodePlaintextSize chunkCount sealedChunkSize headerSize payloadChunkSize chunkOverhead
  by_cases hp : p = 0
  · subst hp; rfl
  · have hpos : 0 < p := Nat.pos_of_ne_zero hp
    let q := (p - 1) / 32768
    let r := (p - 1) % 32768
    have hr : r < 32768 := Nat.mod_lt (p - 1) (by decide)
    have hpEq : p = q * 32768 + (r + 1) := by
      have hdm := Nat.div_add_mod (p - 1) 32768
      dsimp only [q, r]; omega
    by_cases hFull : r = 32767
    · have hpMul : p = (q + 1) * 32768 := by omega
      have hDiv : p / 32768 = q + 1 := by
        rw [hpMul, Nat.mul_div_cancel _ (by decide)]
      have hMod : p % 32768 = 0 := by
        rw [hpMul, Nat.mul_mod_left]
      simp only [hp, ↓reduceIte, hDiv, hMod]
      dsimp only [q]; omega
    · have hr1 : r + 1 < 32768 := by omega
      have hdm := div_mod_add_mul q (r + 1) 32768 hr1
      have hDiv : p / 32768 = q := by rw [hpEq]; exact hdm.1
      have hMod : p % 32768 = r + 1 := by rw [hpEq]; exact hdm.2
      have hModNe : r + 1 ≠ 0 := by omega
      simp only [hp, ↓reduceIte, hDiv, hMod, hModNe]
      dsimp only [q]; omega

/-! ### Theorem 1 & 2: Exact Bijection (`decode_encode` & `encode_decode`) -/

/-- Left inverse: decoding any encoded plaintext size recovers `some p` exactly. -/
theorem decode_encode (p : Nat) :
    decodeCiphertextSize (encodePlaintextSize p) = some p := by
  have hEnc := encodePlaintextSize_eq_split p
  have hr : p % 32768 < 32768 := Nat.mod_lt p (by decide)
  have hp : (p / 32768) * 32768 + p % 32768 = p := by
    have hdm := Nat.div_add_mod p 32768
    omega
  rw [hEnc]
  unfold decodeCiphertextSize
  change (if (68 + p / 32768 * 32796 + if p % 32768 = 0 then 0 else p % 32768 + 28) < 68 then none
    else
      if ((68 + p / 32768 * 32796 + if p % 32768 = 0 then 0 else p % 32768 + 28) - 68) % 32796 = 0 then
        some (((68 + p / 32768 * 32796 + if p % 32768 = 0 then 0 else p % 32768 + 28) - 68) / 32796 * 32768)
      else if ((68 + p / 32768 * 32796 + if p % 32768 = 0 then 0 else p % 32768 + 28) - 68) % 32796 ≤ 28 then
        none
      else
        some (((68 + p / 32768 * 32796 + if p % 32768 = 0 then 0 else p % 32768 + 28) - 68) / 32796 * 32768 +
          (((68 + p / 32768 * 32796 + if p % 32768 = 0 then 0 else p % 32768 + 28) - 68) % 32796 - 28))) = some p
  have hGe : ¬ (68 + p / 32768 * 32796 + (if p % 32768 = 0 then 0 else p % 32768 + 28) < 68) := by omega
  simp only [hGe, ↓reduceIte]
  have hSub : 68 + p / 32768 * 32796 + (if p % 32768 = 0 then 0 else p % 32768 + 28) - 68 =
      p / 32768 * 32796 + (if p % 32768 = 0 then 0 else p % 32768 + 28) := by omega
  rw [hSub]
  by_cases hr0 : p % 32768 = 0
  · simp only [hr0, ↓reduceIte, Nat.add_zero]
    have hdm := div_mod_add_mul (p / 32768) 0 32796 (by decide)
    simp only [Nat.add_zero] at hdm
    rw [hdm.1, hdm.2]
    simp only [↓reduceIte]
    rw [hr0, Nat.add_zero] at hp
    exact congrArg some hp
  · simp only [hr0, ↓reduceIte]
    have hrBound : p % 32768 + 28 < 32796 := by omega
    have hdm := div_mod_add_mul (p / 32768) (p % 32768 + 28) 32796 hrBound
    have hNe0 : p % 32768 + 28 ≠ 0 := by omega
    have hNotLe : ¬ (p % 32768 + 28 ≤ 28) := by omega
    rw [hdm.1, hdm.2]
    simp only [hNe0, hNotLe, ↓reduceIte, Nat.add_sub_cancel]
    exact congrArg some hp

/-- Right inverse on all valid ciphertext sizes: if `decodeCiphertextSize c = some p`, then
    `encodePlaintextSize p = c`. -/
theorem encode_decode {c p : Nat} (h : decodeCiphertextSize c = some p) :
    encodePlaintextSize p = c := by
  unfold decodeCiphertextSize sealedChunkSize headerSize payloadChunkSize chunkOverhead at h
  dsimp only at h
  by_cases hlt : c < 68
  · simp [hlt] at h
  · simp only [hlt, ↓reduceIte] at h
    have hRemLt : (c - 68) % 32796 < 32796 := Nat.mod_lt (c - 68) (by decide)
    have hPay : ((c - 68) / 32796) * 32796 + (c - 68) % 32796 = c - 68 := by
      have hdm := Nat.div_add_mod (c - 68) 32796
      omega
    by_cases hrem0 : (c - 68) % 32796 = 0
    · simp only [show (32768 + 28 : Nat) = 32796 from rfl, hrem0, ↓reduceIte, Option.some.injEq] at h
      subst h
      rw [encodePlaintextSize_eq_split]
      unfold sealedChunkSize headerSize payloadChunkSize chunkOverhead
      have hdm := div_mod_add_mul ((c - 68) / 32796) 0 32768 (by decide)
      simp only [Nat.add_zero] at hdm
      rw [hdm.1, hdm.2]
      simp only [↓reduceIte]
      omega
    · simp only [show (32768 + 28 : Nat) = 32796 from rfl, hrem0, ↓reduceIte] at h
      by_cases hSmall : (c - 68) % 32796 ≤ 28
      · simp [hSmall] at h
      · simp only [hSmall, ↓reduceIte, Option.some.injEq] at h
        subst h
        rw [encodePlaintextSize_eq_split]
        unfold sealedChunkSize headerSize payloadChunkSize chunkOverhead
        have hSubLt : (c - 68) % 32796 - 28 < 32768 := by omega
        have hSubNe0 : (c - 68) % 32796 - 28 ≠ 0 := by omega
        have hdm := div_mod_add_mul ((c - 68) / 32796) ((c - 68) % 32796 - 28) 32768 hSubLt
        rw [hdm.1, hdm.2]
        simp only [hSubNe0, ↓reduceIte]
        omega

/-- Strict injectivity of `encodePlaintextSize`. -/
theorem encode_injective {p₁ p₂ : Nat}
    (h : encodePlaintextSize p₁ = encodePlaintextSize p₂) : p₁ = p₂ := by
  have h1 := decode_encode p₁
  have h2 := decode_encode p₂
  rw [h] at h1
  rw [h1] at h2
  exact Option.some.inj h2

/-! ### Theorem 3: Exact Image Characterization -/

theorem valid_iff_in_image (c : Nat) :
    validCiphertextSize c ↔ ∃ p, encodePlaintextSize p = c := by
  unfold validCiphertextSize
  constructor
  · intro h
    cases hd : decodeCiphertextSize c with
    | none => simp [hd] at h
    | some p => exact ⟨p, encode_decode hd⟩
  · intro ⟨p, hp⟩
    subst hp
    simp [decode_encode p]

/-! ### Theorem 4: Strict Monotonicity -/

theorem chunkCount_monotone {p₁ p₂ : Nat} (h : p₁ ≤ p₂) :
    chunkCount p₁ ≤ chunkCount p₂ := by
  unfold chunkCount
  by_cases h1 : p₁ = 0
  · simp [h1]
  · have h2 : p₂ ≠ 0 := by omega
    simp only [h1, h2, ↓reduceIte]
    have hDiv : (p₁ - 1) / payloadChunkSize ≤ (p₂ - 1) / payloadChunkSize :=
      Nat.div_le_div_right (by omega)
    omega

theorem encode_strictMono {p₁ p₂ : Nat} (h : p₁ < p₂) :
    encodePlaintextSize p₁ < encodePlaintextSize p₂ := by
  unfold encodePlaintextSize
  have hcc : chunkCount p₁ ≤ chunkCount p₂ := chunkCount_monotone (Nat.le_of_lt h)
  unfold chunkOverhead
  omega

/-! ### Theorem 5: Chunk Boundary 29-Byte Jump -/

/-- Crossing any 32,768-byte chunk boundary by 1 plaintext byte increases ciphertext length
    by exactly `29` bytes (1 byte payload + 28 bytes new chunk nonce & GCM tag). -/
theorem chunk_boundary_jump (k : Nat) :
    encodePlaintextSize (k * 32768 + 1) = encodePlaintextSize (k * 32768) + 29 := by
  rw [encodePlaintextSize_eq_split (k * 32768 + 1), encodePlaintextSize_eq_split (k * 32768)]
  have hdm1 := div_mod_add_mul k 1 payloadChunkSize (by decide)
  have hdm0 := div_mod_add_mul k 0 payloadChunkSize (by decide)
  simp only [Nat.add_zero] at hdm0
  change headerSize + ((k * payloadChunkSize + 1) / payloadChunkSize) * sealedChunkSize +
      (if (k * payloadChunkSize + 1) % payloadChunkSize = 0 then 0
       else (k * payloadChunkSize + 1) % payloadChunkSize + chunkOverhead) =
    headerSize + ((k * payloadChunkSize) / payloadChunkSize) * sealedChunkSize +
      (if (k * payloadChunkSize) % payloadChunkSize = 0 then 0
       else (k * payloadChunkSize) % payloadChunkSize + chunkOverhead) + 29
  rw [hdm1.1, hdm1.2, hdm0.1, hdm0.2]
  unfold chunkOverhead
  simp

/-! ### Theorem 6: Forbidden Ciphertext Size Gaps (28 Impossible Sizes Every 32,796 Bytes) -/

/-- For every chunk index `k` and every remainder `1 ≤ r ≤ 28`, the byte length
    `68 + k * 32796 + r` can NEVER be produced by Cryptomator Vault Format 8. -/
theorem impossible_ciphertext_gap (k r : Nat) (h1 : 1 ≤ r) (h2 : r ≤ 28) :
    decodeCiphertextSize (68 + k * 32796 + r) = none := by
  unfold decodeCiphertextSize headerSize sealedChunkSize payloadChunkSize chunkOverhead
  have hNotLt : ¬ (68 + k * 32796 + r < 68) := by omega
  simp only [hNotLt, ↓reduceIte]
  have hSub : 68 + k * 32796 + r - 68 = k * 32796 + r := by omega
  rw [hSub]
  have hdm := div_mod_add_mul k r 32796 (by omega)
  rw [hdm.2]
  have hNe0 : r ≠ 0 := by omega
  have hLe28 : r ≤ 28 := h2
  simp [hNe0, hLe28]

/-- Any file shorter than the 68-byte Cryptomator header is also invalid. -/
theorem short_file_invalid (c : Nat) (h : c < headerSize) :
    decodeCiphertextSize c = none := by
  simp [decodeCiphertextSize, h]

/-! ### Theorem 7: Range Read Bounds & Zero-Overfetch Chunk Minimality -/

theorem ciphertextRange_bounds (p offset count : Nat)
    (hCount : count > 0) (hOff : offset < p) :
    let r := ciphertextRange p offset count
    r.fromByte ≤ r.toByte ∧ r.toByte ≤ encodePlaintextSize p := by
  dsimp only [ciphertextRange]
  constructor
  · apply Nat.le_min.mpr
    constructor
    · -- chunkStart (offset / 32768) ≤ encodePlaintextSize p
      rw [encodePlaintextSize_eq_split p]
      unfold chunkStart
      have hDivLe : offset / payloadChunkSize ≤ p / payloadChunkSize :=
        Nat.div_le_div_right (Nat.le_of_lt hOff)
      have hMulLe : (offset / payloadChunkSize) * sealedChunkSize ≤ (p / payloadChunkSize) * sealedChunkSize :=
        Nat.mul_le_mul_right sealedChunkSize hDivLe
      omega
    · -- chunkStart (offset / 32768) ≤ chunkStart ((offset + max 1 count - 1) / 32768 + 1)
      unfold chunkStart
      have hMax : max 1 count = count := Nat.max_eq_right hCount
      have hDivLe : offset / payloadChunkSize ≤ (offset + max 1 count - 1) / payloadChunkSize := by
        rw [hMax]
        exact Nat.div_le_div_right (by omega)
      have hMulLe : (offset / payloadChunkSize) * sealedChunkSize ≤
          ((offset + max 1 count - 1) / payloadChunkSize + 1) * sealedChunkSize :=
        Nat.mul_le_mul_right sealedChunkSize (by omega)
      omega
  · exact Nat.min_le_left _ _

/-- **Zero Over-Fetch & Zero Under-Fetch Chunk Minimality Theorem**:
    Chunk `i` (covering plaintext bytes `[i * 32768, (i + 1) * 32768)`) intersects the requested
    non-empty plaintext range `[offset, offset + count)` IF AND ONLY IF
    `firstChunk ≤ i ∧ i ≤ lastChunk`. -/
theorem chunk_intersects_range_iff (offset count i : Nat) (hCount : count > 0) :
    (i * payloadChunkSize < offset + count ∧ offset < (i + 1) * payloadChunkSize) ↔
      (offset / payloadChunkSize ≤ i ∧ i ≤ (offset + count - 1) / payloadChunkSize) := by
  unfold payloadChunkSize
  have hOffDm := Nat.div_add_mod offset 32768
  have hOffMod := Nat.mod_lt offset (by decide : 0 < 32768)
  have hEndDm := Nat.div_add_mod (offset + count - 1) 32768
  have hEndMod := Nat.mod_lt (offset + count - 1) (by decide : 0 < 32768)
  constructor <;> intro ⟨h1, h2⟩ <;> omega

/-! ### Theorem 8: Exact `Int64` Non-Saturating Domain Boundary (`Nat` vs C# `long`) -/

/-- Exact signed 64-bit integer maximum (`System.Int64.MaxValue = 2^63 - 1`). -/
def int64MaxValue : Nat := 9223372036854775807

/-- Exact largest plaintext byte length whose Cryptomator Vault Format 8 ciphertext size fits
    in a signed 64-bit `long` (`Int64`) without saturation or overflow. -/
def maxExactPlaintextInt64 : Nat := 9215497466265925459

#guard encodePlaintextSize maxExactPlaintextInt64 == int64MaxValue
#guard encodePlaintextSize (maxExactPlaintextInt64 + 1) > int64MaxValue

/-- **Exact `Int64` Bijection Domain Boundary (`int64_exact_bijection_domain`)**:
    Precisely delineates where C# `long` arithmetic matches the unbounded `Nat` bijection 1:1
    vs where 64-bit signed saturation is required:
    1. `encodePlaintextSize maxExactPlaintextInt64 = Int64.MaxValue` (`9223372036854775807`),
    2. `encodePlaintextSize (maxExactPlaintextInt64 + 1) > Int64.MaxValue`,
    3. For every `p : Nat`, `encodePlaintextSize p ≤ Int64.MaxValue ↔ p ≤ maxExactPlaintextInt64`. -/
theorem int64_exact_bijection_domain :
    encodePlaintextSize maxExactPlaintextInt64 = int64MaxValue ∧
    encodePlaintextSize (maxExactPlaintextInt64 + 1) > int64MaxValue ∧
    (∀ p : Nat, encodePlaintextSize p ≤ int64MaxValue ↔ p ≤ maxExactPlaintextInt64) := by
  have hAt : encodePlaintextSize maxExactPlaintextInt64 = int64MaxValue := by decide
  have hNext : encodePlaintextSize (maxExactPlaintextInt64 + 1) > int64MaxValue := by decide
  refine ⟨hAt, hNext, ?_⟩
  intro p
  constructor
  · intro hLe
    by_cases hp : p ≤ maxExactPlaintextInt64
    · exact hp
    · exfalso
      have hGt : maxExactPlaintextInt64 < p := by omega
      have hStrict := encode_strictMono hGt
      rw [hAt] at hStrict
      omega
  · intro hLe
    by_cases hEq : p = maxExactPlaintextInt64
    · subst hEq; rw [hAt]; exact Nat.le_refl _
    · have hLt : p < maxExactPlaintextInt64 := by omega
      have hStrict := encode_strictMono hLt
      rw [hAt] at hStrict
      omega

end AiFactory.Formal.CryptomatorChunkArithmetic
