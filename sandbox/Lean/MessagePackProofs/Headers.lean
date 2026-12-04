/-
Arithmetic on lengths that come off the wire, or that size a write: the places where a 32-bit sum, difference
or product of an untrusted number could wrap.

  length32_nonneg        an accepted array32 / map32 / str32 / bin32 / ext32 length is a non-negative int
  payloadTokenSize_exact `byteCount > int.MaxValue - headerSize` rejects exactly the tokens whose total size is
                         not an int; an accepted `headerSize + byteCount` is the true sum, so `tokenSize` is
                         never negative (a negative one would stall the retry loops over a sequence)
  insufficient_iff       `source.Length - headerSize < byteCount` is true exactly when the token does not fit,
                         so the slice taken on Success is inside the source
  fits_iff               the write side's `destination.Length - headerSize >= value.Length`
  worst_case_exact       `length * 3 + 5` up to MaxWorstCaseStringLength, and the first length where it wraps
  ensurePayload_iff      the JSON converter's unsigned compare rejects a negative length and an overrun

Signed facts are stated over `toInt` and proved with omega, standard axioms only. Premises: the transcription,
and that each call site meets the stated side conditions (a header of 1 to 6 bytes that was read from the source,
non-negative lengths). tests/MessagePack.Tests/LeanModelVectorTests.cs compares `length32` and
`payloadTokenSize` with the header readers at the boundaries.
-/
import Std.Tactic.BVDecide

namespace MessagePack.Headers

/-! ## Lengths read off the wire (MessagePackPrimitives.Read.cs)

An `int` is a `BitVec 32` read signed (`toInt`); a `uint` is the same bits read unsigned (`toNat`). -/

/-- array32 / map32 / str32 / bin32 / ext32: `if (c > int.MaxValue) TokenMismatch; count = (int)c` -/
def length32 (c : BitVec 32) : Option (BitVec 32) :=
  if c > 0x7fffffff then none else some c

/-- an accepted 32-bit length is a non-negative int with the wire's value -/
theorem length32_nonneg (c v : BitVec 32) (h : length32 c = some v) : 0 ≤ v.toInt ∧ v.toInt = c.toNat := by
  have hi := BitVec.toInt_eq_toNat_cond v
  unfold length32 at h
  by_cases hc : c > 0x7fffffff
  · simp only [hc, ↓reduceIte] at h
    cases h
  · simp only [hc, ↓reduceIte, Option.some.injEq] at h
    subst h
    constructor <;> bv_omega

/-- `TryReadBinary` / `TryReadString` / `TryReadStringSpan` after the header:
`if (byteCount > int.MaxValue - headerSize) TokenMismatch; tokenSize = headerSize + byteCount` -/
def payloadTokenSize (headerSize byteCount : BitVec 32) : Option (BitVec 32) :=
  if (0x7fffffff - headerSize).slt byteCount then none else some (headerSize + byteCount)

/-- The guard rejects exactly the tokens whose total size is not an int, and an accepted size is the true sum:
positive, never wrapped. A header is 1 to 6 bytes and the byte count is a non-negative int. -/
theorem payloadTokenSize_exact (hs bc : BitVec 32) (hh : 1 ≤ hs.toInt ∧ hs.toInt ≤ 6) (hb : 0 ≤ bc.toInt) :
    (payloadTokenSize hs bc = none ↔ 2147483647 < hs.toInt + bc.toInt) ∧
      ∀ t, payloadTokenSize hs bc = some t → t.toInt = hs.toInt + bc.toInt := by
  have h1 := BitVec.toInt_eq_toNat_cond hs
  have h2 := BitVec.toInt_eq_toNat_cond bc
  have h3 := BitVec.toInt_eq_toNat_cond (0x7fffffff - hs)
  have h4 := BitVec.toInt_eq_toNat_cond (hs + bc)
  unfold payloadTokenSize
  by_cases hc : (0x7fffffff - hs).slt bc = true
  · have hc' := hc
    simp only [BitVec.slt, decide_eq_true_eq] at hc'
    simp only [hc, ↓reduceIte, true_iff]
    refine ⟨by bv_omega, fun t h => by cases h⟩
  · have hc' := hc
    simp only [BitVec.slt, decide_eq_true_eq] at hc'
    simp only [hc]
    refine ⟨⟨(fun h => by cases h), (fun h => by bv_omega)⟩, fun t h => ?_⟩
    have h := Option.some.inj h
    subst h
    bv_omega

/-- `if (source.Length - headerSize < byteCount) InsufficientBuffer`, reached after a header of `headerSize`
bytes was read from `source`: true exactly when the token does not fit the source. So on Success
`source.Slice(headerSize, byteCount)` is inside the source. -/
theorem insufficient_iff (len hs bc : BitVec 32) (hh : 0 ≤ hs.toInt) (hl : hs.toInt ≤ len.toInt)
    (hb : 0 ≤ bc.toInt) : (len - hs).slt bc = true ↔ len.toInt < hs.toInt + bc.toInt := by
  have h1 := BitVec.toInt_eq_toNat_cond hs
  have h2 := BitVec.toInt_eq_toNat_cond bc
  have h3 := BitVec.toInt_eq_toNat_cond len
  have h4 := BitVec.toInt_eq_toNat_cond (len - hs)
  simp only [BitVec.slt, decide_eq_true_eq]
  constructor <;> intro h <;> bv_omega

/-! ## Sizes on the write side (MessagePackPrimitives.TryWrite.cs, Write.cs) -/

/-- `if (destination.Length - headerSize >= value.Length)`, the subtraction form: true exactly when header and
payload fit the destination, for any non-negative lengths (the difference may be negative, it never wraps) -/
theorem fits_iff (dest hs n : BitVec 32) (hd : 0 ≤ dest.toInt) (hh : 1 ≤ hs.toInt ∧ hs.toInt ≤ 6)
    (hn : 0 ≤ n.toInt) : n.sle (dest - hs) = true ↔ hs.toInt + n.toInt ≤ dest.toInt := by
  have h1 := BitVec.toInt_eq_toNat_cond hs
  have h2 := BitVec.toInt_eq_toNat_cond n
  have h3 := BitVec.toInt_eq_toNat_cond dest
  have h4 := BitVec.toInt_eq_toNat_cond (dest - hs)
  simp only [BitVec.sle, decide_eq_true_eq]
  constructor <;> intro h <;> bv_omega

/-- `MaxWorstCaseStringLength = (int.MaxValue - 5) / 3` -/
def maxWorstCaseStringLength : BitVec 32 := 715827880

theorem maxWorstCaseStringLength_eq : (2147483647 - 5) / 3 = 715827880 := by decide

/-- `GetMaxStringByteCount`: up to the threshold, `length * 3 + 5` is the true value (no wrap, positive) -/
theorem worst_case_exact (length : BitVec 32) (h0 : 0 ≤ length.toInt)
    (h : length.sle maxWorstCaseStringLength = true) : (length * 3 + 5).toInt = length.toInt * 3 + 5 := by
  have h1 := BitVec.toInt_eq_toNat_cond length
  have h2 := BitVec.toInt_eq_toNat_cond (length * 3 + 5)
  have h3 := BitVec.toInt_eq_toNat_cond maxWorstCaseStringLength
  simp only [BitVec.sle, decide_eq_true_eq] at h
  unfold maxWorstCaseStringLength at h h3
  bv_omega

/-- one char past the threshold the same expression is negative, which is why the huge path exists -/
theorem worst_case_threshold_tight : ((715827881 : BitVec 32) * 3 + 5).toInt < 0 := by decide

/-! ## JSON conversion (MessagePackSerializer.Json.cs) -/

/-- `EnsurePayload`: `if ((uint)length > (uint)(source.Length - start)) throw`, with `start` inside the source.
It throws exactly for a negative length or one that runs past the source. -/
theorem ensurePayload_iff (len start length : BitVec 32) (hs : 0 ≤ start.toInt)
    (hl : start.toInt ≤ len.toInt) :
    length > len - start ↔ (length.toInt < 0 ∨ len.toInt - start.toInt < length.toInt) := by
  have h1 := BitVec.toInt_eq_toNat_cond len
  have h2 := BitVec.toInt_eq_toNat_cond start
  have h3 := BitVec.toInt_eq_toNat_cond length
  constructor <;> intro h <;> bv_omega

end MessagePack.Headers
