/-
A model of the timestamp extension: MessagePackPrimitives.UnsafeWriteTimestamp and TryReadTimestamp, from the
ticks of a UTC DateTime to the three wire forms (timestamp32 / 64 / 96) and back.

  roundtrip           every DateTime value (0 .. MaxValue.Ticks) survives a write and a read
  pack_form           the writer picks timestamp32 exactly when the nanoseconds are 0 and the seconds fit 32
                      bits, timestamp64 for other seconds below 2^34, timestamp96 for the rest
  read_in_range       whatever the bytes, the ticks an accepted token yields are inside DateTime's range, so
                      `new DateTime(ticks, Utc)` cannot throw on hostile input
  fast64_eq_checked   the fast paths, which skip the range checks, return what the fully checked slow path
  fast32_eq_checked   returns on the same fields
  range_check_signed  the biased unsigned compare is the signed range test, wraparound included
  checked_exact       ticks that pass the checks are exact (the 64-bit arithmetic did not wrap)
  checked_in_range    the slow path's two range checks are enough: 253402300799 seconds and 999999999
                      nanoseconds are exactly DateTime.MaxValue, so the ticks never need a test of their own.
                      (The slow path used to have one, `ticks > DateTime.MaxValue.Ticks`, with a comment saying
                      the sub-second part could push past MaxValue. This theorem is why it was removed.)

The arithmetic (division, remainder and multiplication by constants) is proved over the natural numbers with
omega and uses the standard axioms only; the bit packing is proved with bv_decide, which adds one axiom per
call (see Int64Lanes.lean). Not modelled: the Local-to-UTC conversion before the write, the ext header
parsing and its other-type / other-length rejections, short buffers, and the byte layout itself (the vectors
in LeanModelVectorTests cover that on samples).
-/
import Std.Tactic.BVDecide

namespace MessagePack.Timestamp

/-! ## Model (MessagePackPrimitives.UnsafeWriteTimestamp / TryReadTimestamp) -/

def ticksPerSecond : BitVec 64 := 10000000
def bclSecondsAtUnixEpoch : BitVec 64 := 62135596800
/-- `DateTime.MaxValue.Ticks` -/
def maxTicks : BitVec 64 := 3155378975999999999
def minTimestampSeconds : BitVec 64 := -62135596800
def maxTimestampSeconds : BitVec 64 := 253402300799

/-- What a write leaves in the buffer. `fix` is `[code][0xff][payload, big-endian]`, of which `len - 2` payload
bytes belong to the token (timestamp32: code 0xd6, len 6; timestamp64: code 0xd7, len 10). `ext96` is
`[0xc7][12][0xff][nanoseconds][seconds]`, 15 bytes. -/
inductive Wire where
  | fix (code : BitVec 8) (payload : BitVec 64) (len : BitVec 32)
  | ext96 (nanoseconds : BitVec 32) (seconds : BitVec 64)

/-- the flat timestamp32/64 path: `wide` picks the code, the payload shift and the length -/
def fixToken (data64 wide : BitVec 64) : Wire :=
  .fix ((0xd6 : BitVec 8) + wide.setWidth 8) (data64 <<< (((1 : BitVec 64) - wide) <<< 5))
    ((6 : BitVec 32) + (wide.setWidth 32 <<< 2))

/-- `1` when `hi` is non-zero: `(hi | (0 - hi)) >> 63` -/
def wideOf (hi : BitVec 64) : BitVec 64 := (hi ||| ((0 : BitVec 64) - hi)) >>> 63

/-- the body of `UnsafeWriteTimestamp` after the seconds / nanoseconds split -/
def pack (seconds nanoseconds : BitVec 64) : Wire :=
  if seconds >>> 34 = 0 then
    let data64 := (nanoseconds <<< 34) ||| seconds
    fixToken data64 (wideOf (data64 >>> 32))
  else
    .ext96 (nanoseconds.setWidth 32) seconds

/-- `UnsafeWriteTimestamp` on a UTC value's ticks (signed division and remainder, as C# `/` and `%` on long) -/
def write (ticks : BitVec 64) : Wire :=
  pack (ticks.sdiv ticksPerSecond - bclSecondsAtUnixEpoch) (ticks.srem ticksPerSecond * 100)

/-- `(seconds + BclSecondsAtUnixEpoch) * TicksPerSecond + nanoseconds / NanosecondsPerTick`, wrapping -/
def ticksOf (seconds nanoseconds : BitVec 64) : BitVec 64 :=
  (seconds + bclSecondsAtUnixEpoch) * ticksPerSecond + nanoseconds.sdiv 100

/-- The tail of `TryReadTimestampSlow`, after the form's switch has produced seconds and nanoseconds: the two
range checks, then the ticks. -/
def readChecked (seconds nanoseconds : BitVec 64) : Option (BitVec 64) :=
  if seconds - minTimestampSeconds > maxTimestampSeconds - minTimestampSeconds ∨ nanoseconds ≥ 1000000000 then none
  else some (ticksOf seconds nanoseconds)

/-- `TryReadTimestamp`: the ticks handed to `new DateTime(ticks, Utc)`, or `none` for `TokenMismatch`. The
timestamp32/64 arms are the fast paths (no range check); the ext96 arm is `TryReadTimestampSlow`. -/
def read (w : Wire) : Option (BitVec 64) :=
  match w with
  | .fix code payload _ =>
    if code = 0xd7 then
      let nanoseconds := payload >>> 34
      let seconds := payload &&& 0x3FFFFFFFF
      if nanoseconds < 1000000000 then some (ticksOf seconds nanoseconds) else none
    else if code = 0xd6 then
      some (((payload >>> 32) + bclSecondsAtUnixEpoch) * ticksPerSecond)
    else none
  | .ext96 nanoseconds seconds => readChecked seconds (nanoseconds.setWidth 64)

/-! ## Arithmetic facts (natural numbers, by omega) -/

/-- Ticks of a DateTime are in [0, MaxValue.Ticks], so the signed division and remainder are the unsigned ones,
and the quotient and remainder obey the usual identities without wrapping. -/
theorem div_facts (t : BitVec 64) (h : t ≤ 3155378975999999999) :
    ∃ q r : BitVec 64, t.sdiv 10000000 = q ∧ t.srem 10000000 = r ∧ r < 10000000 ∧ q ≤ 315537897599 ∧
      t = q * 10000000 + r := by
  have hm : t.msb = false := by bv_decide
  have hc : (10000000 : BitVec 64).msb = false := by decide
  have hle := BitVec.le_def.mp h
  simp only [BitVec.reduceToNat] at hle
  refine ⟨t / 10000000, t % 10000000, ?_, ?_, ?_, ?_, ?_⟩
  · rw [BitVec.sdiv_eq, hm, hc]; rfl
  · rw [BitVec.srem_eq, hm, hc]
  · rw [BitVec.lt_def, BitVec.toNat_umod]
    simp only [BitVec.reduceToNat]
    omega
  · rw [BitVec.le_def, BitVec.toNat_udiv]
    simp only [BitVec.reduceToNat]
    omega
  · apply BitVec.eq_of_toNat_eq
    rw [BitVec.toNat_add, BitVec.toNat_mul, BitVec.toNat_udiv, BitVec.toNat_umod]
    simp only [BitVec.reduceToNat]
    omega

/-- nanoseconds = remainder * 100 stays below 10^9, and dividing it by 100 gives the remainder back -/
theorem nanos_facts (r : BitVec 64) (h : r < 10000000) :
    r * 100 < 1000000000 ∧ (r * 100).sdiv 100 = r := by
  have hlt := BitVec.lt_def.mp h
  simp only [BitVec.reduceToNat] at hlt
  have hn : (r * 100).toNat = r.toNat * 100 := by
    rw [BitVec.toNat_mul]
    simp only [BitVec.reduceToNat]
    omega
  have hm : (r * 100).msb = false := by
    rw [BitVec.msb_eq_decide, hn]
    simp only [decide_eq_false_iff_not]
    omega
  have hc : (100 : BitVec 64).msb = false := by decide
  refine ⟨?_, ?_⟩
  · rw [BitVec.lt_def, hn]
    simp only [BitVec.reduceToNat]
    omega
  · rw [BitVec.sdiv_eq, hm, hc]
    show r * 100 / 100 = r
    apply BitVec.eq_of_toNat_eq
    rw [BitVec.toNat_udiv, hn]
    simp only [BitVec.reduceToNat]
    omega

/-! ## Bit facts (by bv_decide, no multiplication or division) -/

/-- The timestamp32/64 packing on nanoseconds below 2^30 and seconds below 2^34: `wide` is 0 exactly when the
nanoseconds are 0 and the seconds fit 32 bits, and each form's payload gives both fields back. -/
theorem pack_facts (n s : BitVec 64) (hn : n < 1000000000) (hs : s >>> 34 = 0) :
    (wideOf ((n <<< 34 ||| s) >>> 32) = 0 ∧ n = 0 ∧ s < 0x100000000 ∧ ((n <<< 34 ||| s) <<< 32) >>> 32 = s) ∨
    (wideOf ((n <<< 34 ||| s) >>> 32) = 1 ∧ ¬(n = 0 ∧ s < 0x100000000) ∧
      (n <<< 34 ||| s) >>> 34 = n ∧ (n <<< 34 ||| s) &&& 0x3FFFFFFFF = s) := by
  unfold wideOf
  bv_decide

theorem read_fixToken0 (d : BitVec 64) :
    read (fixToken d 0) = some (((d <<< 32) >>> 32 + bclSecondsAtUnixEpoch) * ticksPerSecond) := by
  simp [read, fixToken]

theorem read_fixToken1 (d : BitVec 64) :
    read (fixToken d 1) =
      if d >>> 34 < 1000000000 then some (ticksOf (d &&& 0x3FFFFFFFF) (d >>> 34)) else none := by
  simp [read, fixToken]

theorem ticksOf_zero (s : BitVec 64) : ticksOf s 0 = (s + bclSecondsAtUnixEpoch) * ticksPerSecond := by
  simp [ticksOf]

/-- the ext96 range check `(ulong)(seconds - Min) > (ulong)(Max - Min)` rejects exactly the seconds outside
[Min, Max], wraparound of `seconds - Min` included -/
theorem range_check (s : BitVec 64) :
    s - minTimestampSeconds > maxTimestampSeconds - minTimestampSeconds ↔
      ¬(s + bclSecondsAtUnixEpoch ≤ 315537897599) := by
  unfold minTimestampSeconds maxTimestampSeconds bclSecondsAtUnixEpoch
  constructor <;> intro h <;> bv_omega

theorem range_check_signed (s : BitVec 64) :
    s - minTimestampSeconds > maxTimestampSeconds - minTimestampSeconds ↔
      s.toInt < -62135596800 ∨ 253402300799 < s.toInt := by
  have hi := BitVec.toInt_eq_toNat_cond s
  unfold minTimestampSeconds maxTimestampSeconds
  constructor <;> intro h <;> bv_omega

/-! ## Round trip -/

/-- Whichever of the three forms `pack` picks, `read` computes the ticks of the same seconds and nanoseconds. -/
theorem read_pack (s n : BitVec 64) (hn : n < 1000000000) (hrange : s + bclSecondsAtUnixEpoch ≤ 315537897599) :
    read (pack s n) = some (ticksOf s n) := by
  unfold pack
  by_cases h34 : s >>> 34 = 0
  · simp only [h34, ↓reduceIte]
    rcases pack_facts n s hn h34 with ⟨hw, hn0, _, hpay⟩ | ⟨hw, _, hd34, hdm⟩
    · rw [hw, read_fixToken0, hpay, hn0, ticksOf_zero]
    · rw [hw, read_fixToken1, hd34, hdm]
      simp only [hn, ↓reduceIte]
  · simp only [h34, ↓reduceIte]
    have hz : (n.setWidth 32).setWidth 64 = n := by bv_decide
    have hr : ¬(s - minTimestampSeconds > maxTimestampSeconds - minTimestampSeconds) := by
      rw [range_check]; exact fun g => g hrange
    have hn' : ¬(n ≥ 1000000000) := by bv_decide
    simp only [read, readChecked, hz, hr, hn', or_self, ↓reduceIte]

/-- Every DateTime value survives a write and a read, in whichever of the three forms the writer picks. -/
theorem roundtrip (t : BitVec 64) (h : t ≤ maxTicks) : read (write t) = some t := by
  obtain ⟨q, r, hq, hr, hrlt, hqle, ht⟩ := div_facts t h
  obtain ⟨hnlt, hndiv⟩ := nanos_facts r hrlt
  have hsq : q - bclSecondsAtUnixEpoch + bclSecondsAtUnixEpoch = q := by
    unfold bclSecondsAtUnixEpoch; bv_decide
  have hticks : ticksOf (q - bclSecondsAtUnixEpoch) (r * 100) = t := by
    rw [ticksOf, hsq, hndiv]; exact ht.symm
  have hw : write t = pack (q - bclSecondsAtUnixEpoch) (r * 100) := by
    rw [write]; unfold ticksPerSecond; rw [hq, hr]
  rw [hw, read_pack _ _ hnlt (by rw [hsq]; exact hqle), hticks]

/-! ## What a reader accepts

These hold for every payload, not only for what the writer produces. -/

/-- When seconds + epoch is small enough, `ticksOf` does not wrap: its value is the exact one. -/
theorem ticksOf_toNat (s n : BitVec 64) (hu : (s + bclSecondsAtUnixEpoch).toNat ≤ 315537897599)
    (hn : n < 1000000000) :
    (ticksOf s n).toNat = (s + bclSecondsAtUnixEpoch).toNat * 10000000 + n.toNat / 100 := by
  have hlt := BitVec.lt_def.mp hn
  simp only [BitVec.reduceToNat] at hlt
  have hm : n.msb = false := by
    rw [BitVec.msb_eq_decide]
    simp only [decide_eq_false_iff_not]
    omega
  have hc : (100 : BitVec 64).msb = false := by decide
  have hd : n.sdiv 100 = n / 100 := by rw [BitVec.sdiv_eq, hm, hc]; rfl
  rw [ticksOf, hd, BitVec.toNat_add, BitVec.toNat_mul, BitVec.toNat_udiv]
  unfold ticksPerSecond
  simp only [BitVec.reduceToNat]
  omega

/-- the timestamp64 fast path checks only `nanoseconds < 10^9`: the ticks are exact and inside DateTime's range
for every 34-bit seconds field, so the slow path's range checks would never fire -/
theorem fast64_exact (d : BitVec 64) (h : d >>> 34 < 1000000000) :
    (ticksOf (d &&& 0x3FFFFFFFF) (d >>> 34)).toNat =
        ((d &&& 0x3FFFFFFFF).toNat + 62135596800) * 10000000 + (d >>> 34).toNat / 100 ∧
      ticksOf (d &&& 0x3FFFFFFFF) (d >>> 34) ≤ maxTicks := by
  have hs : d &&& 0x3FFFFFFFF < 0x400000000 := by bv_decide
  have hs' := BitVec.lt_def.mp hs
  have hn' := BitVec.lt_def.mp h
  simp only [BitVec.reduceToNat] at hs' hn'
  have hu : ((d &&& 0x3FFFFFFFF) + bclSecondsAtUnixEpoch).toNat = (d &&& 0x3FFFFFFFF).toNat + 62135596800 := by
    rw [BitVec.toNat_add]; unfold bclSecondsAtUnixEpoch; simp only [BitVec.reduceToNat]; omega
  have ht := ticksOf_toNat (d &&& 0x3FFFFFFFF) (d >>> 34) (by rw [hu]; omega) h
  rw [hu] at ht
  refine ⟨ht, ?_⟩
  rw [BitVec.le_def, ht]
  unfold maxTicks
  simp only [BitVec.reduceToNat]
  omega

theorem read_fix64 (d : BitVec 64) (len : BitVec 32) :
    read (.fix 0xd7 d len) =
      if d >>> 34 < 1000000000 then some (ticksOf (d &&& 0x3FFFFFFFF) (d >>> 34)) else none := by
  simp [read]

theorem read_fix32 (d : BitVec 64) (len : BitVec 32) :
    read (.fix 0xd6 d len) = some (((d >>> 32) + bclSecondsAtUnixEpoch) * ticksPerSecond) := by
  simp [read]

theorem fast64_eq_checked (d : BitVec 64) (len : BitVec 32) :
    read (.fix 0xd7 d len) = readChecked (d &&& 0x3FFFFFFFF) (d >>> 34) := by
  have hr : ¬((d &&& 0x3FFFFFFFF) - minTimestampSeconds > maxTimestampSeconds - minTimestampSeconds) := by
    unfold minTimestampSeconds maxTimestampSeconds; bv_decide
  by_cases h : d >>> 34 < 1000000000
  · have hn' : ¬(d >>> 34 ≥ 1000000000) := by bv_decide
    rw [read_fix64, readChecked]
    simp only [h, hr, hn', or_self, ↓reduceIte]
  · have hn' : d >>> 34 ≥ 1000000000 := by bv_decide
    rw [read_fix64, readChecked]
    simp only [h, hn', or_true, ↓reduceIte]

/-- the timestamp32 fast path validates nothing: 32-bit seconds are always inside DateTime's range -/
theorem fast32_exact (d : BitVec 64) :
    (((d >>> 32) + bclSecondsAtUnixEpoch) * ticksPerSecond).toNat = ((d >>> 32).toNat + 62135596800) * 10000000 ∧
      ((d >>> 32) + bclSecondsAtUnixEpoch) * ticksPerSecond ≤ maxTicks := by
  have hs : d >>> 32 < 0x100000000 := by bv_decide
  have hs' := BitVec.lt_def.mp hs
  simp only [BitVec.reduceToNat] at hs'
  have ht : (((d >>> 32) + bclSecondsAtUnixEpoch) * ticksPerSecond).toNat =
      ((d >>> 32).toNat + 62135596800) * 10000000 := by
    rw [BitVec.toNat_mul, BitVec.toNat_add]
    unfold bclSecondsAtUnixEpoch ticksPerSecond
    simp only [BitVec.reduceToNat]
    omega
  refine ⟨ht, ?_⟩
  rw [BitVec.le_def, ht]
  unfold maxTicks
  simp only [BitVec.reduceToNat]
  omega

theorem fast32_eq_checked (d : BitVec 64) (len : BitVec 32) :
    read (.fix 0xd6 d len) = readChecked (d >>> 32) 0 := by
  have hr : ¬((d >>> 32) - minTimestampSeconds > maxTimestampSeconds - minTimestampSeconds) := by
    unfold minTimestampSeconds maxTimestampSeconds; bv_decide
  have hn' : ¬((0 : BitVec 64) ≥ 1000000000) := by decide
  rw [read_fix32, readChecked]
  simp only [hr, hn', or_self, ↓reduceIte, ticksOf_zero]

/-- The slow path's two range checks are all it needs: seconds inside [Min, Max] and nanoseconds below 10^9 put
the ticks at most at 315537897599 * 10^7 + 9999999, which is `DateTime.MaxValue.Ticks` itself. -/
theorem checked_in_range (s n : BitVec 64)
    (hc : ¬(s - minTimestampSeconds > maxTimestampSeconds - minTimestampSeconds ∨ n ≥ 1000000000)) :
    ticksOf s n ≤ maxTicks := by
  have hr : s + bclSecondsAtUnixEpoch ≤ 315537897599 := by
    have := (not_congr (range_check s)).mp (fun g => hc (Or.inl g))
    exact Classical.not_not.mp this
  have hn : n < 1000000000 := by
    have : ¬(n ≥ 1000000000) := fun g => hc (Or.inr g)
    exact BitVec.not_le.mp this
  have hr' := BitVec.le_def.mp hr
  have hn' := BitVec.lt_def.mp hn
  simp only [BitVec.reduceToNat] at hr' hn'
  rw [BitVec.le_def, ticksOf_toNat s n hr' hn]
  unfold maxTicks
  simp only [BitVec.reduceToNat]
  omega

/-- the slow path: once the two range checks pass, the ticks are exact (no wrap) and inside DateTime's range -/
theorem checked_exact (s n t : BitVec 64) (h : readChecked s n = some t) :
    (t.toNat : Int) = (s.toInt + 62135596800) * 10000000 + n.toNat / 100 ∧ t ≤ maxTicks := by
  unfold readChecked at h
  by_cases hc : s - minTimestampSeconds > maxTimestampSeconds - minTimestampSeconds ∨ n ≥ 1000000000
  · simp only [hc, ↓reduceIte] at h
    cases h
  · simp only [hc, ↓reduceIte, Option.some.injEq] at h
    subst h
    have hr : s + bclSecondsAtUnixEpoch ≤ 315537897599 := by
      have := (not_congr (range_check s)).mp (fun g => hc (Or.inl g))
      exact Classical.not_not.mp this
    have hn : n < 1000000000 := by
      have : ¬(n ≥ 1000000000) := fun g => hc (Or.inr g)
      exact BitVec.not_le.mp this
    have hr' := BitVec.le_def.mp hr
    simp only [BitVec.reduceToNat] at hr'
    have ht := ticksOf_toNat s n hr' hn
    have hi := BitVec.toInt_eq_toNat_cond s
    have hu : ((s + bclSecondsAtUnixEpoch).toNat : Int) = s.toInt + 62135596800 := by
      have ha : (s + bclSecondsAtUnixEpoch).toNat = (s.toNat + 62135596800) % 2 ^ 64 := by
        rw [BitVec.toNat_add]; unfold bclSecondsAtUnixEpoch; simp only [BitVec.reduceToNat]
      rw [ha] at hr' ⊢
      omega
    refine ⟨?_, checked_in_range s n hc⟩
    rw [ht]
    omega

/-- Whatever the bytes, a timestamp that `read` accepts is a tick count `new DateTime(ticks)` accepts. -/
theorem read_in_range (w : Wire) (t : BitVec 64) (h : read w = some t) : t ≤ maxTicks := by
  cases w with
  | ext96 n s => exact (checked_exact s (n.setWidth 64) t h).2
  | fix code d len =>
    by_cases h7 : code = 0xd7
    · subst h7; rw [fast64_eq_checked] at h; exact (checked_exact _ _ t h).2
    · by_cases h6 : code = 0xd6
      · subst h6; rw [fast32_eq_checked] at h; exact (checked_exact _ _ t h).2
      · simp only [read, h7, h6, ↓reduceIte] at h
        cases h

/-! ## Which form the writer picks -/

theorem fixToken_zero (d : BitVec 64) : fixToken d 0 = .fix 0xd6 (d <<< 32) 6 := by
  simp [fixToken]

theorem fixToken_one (d : BitVec 64) : fixToken d 1 = .fix 0xd7 d 10 := by
  simp [fixToken]

/-- timestamp32 exactly when the nanoseconds are 0 and the seconds fit 32 bits, timestamp64 for other seconds
below 2^34, timestamp96 for the rest (before 1970 or after 2514) -/
theorem pack_form (s n : BitVec 64) (hn : n < 1000000000) :
    pack s n =
      if s >>> 34 = 0 then
        if n = 0 ∧ s < 0x100000000 then .fix 0xd6 (s <<< 32) 6 else .fix 0xd7 (n <<< 34 ||| s) 10
      else .ext96 (n.setWidth 32) s := by
  unfold pack
  by_cases h34 : s >>> 34 = 0
  · simp only [h34, ↓reduceIte]
    rcases pack_facts n s hn h34 with ⟨hw, hn0, hs32, _⟩ | ⟨hw, hne, _, _⟩
    · rw [hw, fixToken_zero]
      subst hn0
      have hd : ((0 : BitVec 64) <<< 34 ||| s) = s := by bv_decide
      have hc : (0 : BitVec 64) = 0 ∧ s < 0x100000000 := ⟨rfl, hs32⟩
      simp only [hd, hc, and_self, ↓reduceIte]
    · rw [hw, fixToken_one]
      simp only [hne, ↓reduceIte]
  · simp only [h34, ↓reduceIte]

/-! ## Axiom audit -/

#print axioms roundtrip
#print axioms checked_in_range
#print axioms read_in_range
#print axioms pack_form
#print axioms range_check_signed

end MessagePack.Timestamp
