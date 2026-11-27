/-
The int32 counterpart of Int64Lanes.lean: UnsafeWriteInt32, TryReadInt32 (a window of 9 or more) and the
superlanes of Int32ElementCodec, including the mid lane (3-byte tokens) that int64 does not have.

  writeInt32_eq_spec    the table writer picks the smallest msgpack format
  readInt32_eq_spec     the table reader and its nine-byte cold path read every int format at its own width
                        and keep the value exactly when it is an int32
  int32_roundtrip       reading what the writer wrote returns the value and the token length
  fix/wide/midLane_*    the three superlane gates are the value ranges their comments name, never overlap, and
                        each lane's token is the scalar writer's token
  wideAccept_iff        the wide decode gate accepts exactly the 5-byte tokens the scalar reader reads, with
                        the same value
  gate256 / gate128 / gate512_lane / midGate    the movemask and vector-compare forms of the decode gates
  midDecode             `TryDecodeMid8`'s shift-and-mask value is the scalar reader's value

An int32 is small enough to enumerate, so a C# test over all 2^32 values could check the scalar claims on the
compiled code itself, which these proofs cannot. What enumeration does not reach is the reader's input space
(a code and 8 payload bytes) and the mask arithmetic of the gates. Premises as in Int64Lanes.lean.
-/
import MessagePackProofs.Int64Lanes

namespace MessagePack.Int32Lanes

open MessagePack.Int64Lanes (WU8 WU16 WU32 WI8 WI16 WI32 sigBits sigBits_le laneOk)

/-! ## Writer (MessagePackPrimitives.Write.cs) -/

/-- `Int32Formats`: index = `((value >>> 26) & 32) | significantBits(value ^ (value >> 31))` -/
def int32Formats : Array (BitVec 32) := #[
  WU8, WU8, WU8, WU8, WU8, WU8, WU8, WU8, WU8,
  WU16, WU16, WU16, WU16, WU16, WU16, WU16, WU16,
  WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32,
  WI8, WI8, WI8, WI8, WI8, WI8, WI8, WI8,
  WI16, WI16, WI16, WI16, WI16, WI16, WI16, WI16,
  WI32, WI32, WI32, WI32, WI32, WI32, WI32, WI32, WI32, WI32, WI32, WI32, WI32, WI32, WI32, WI32]

/-- What a write leaves in the buffer: `len` bytes are the token, `code` is the first, and `payload` is the
big-endian dword stored right after it (only its top `len - 1` bytes belong to the token). -/
structure Token where
  len : Nat
  code : BitVec 8
  payload : BitVec 32
deriving DecidableEq

def formatOf (v : BitVec 32) : BitVec 32 :=
  let x := v ^^^ v.sshiftRight 31
  let bits := sigBits x.toNat
  let idx := ((v >>> 26) &&& 32).toNat ||| bits
  int32Formats.getD idx 0

def tokenOf (e : BitVec 32) (v : BitVec 32) : Token :=
  let len := (e &&& 0xff).toNat
  ⟨len, (e >>> 8).setWidth 8, v <<< ((5 - len) * 8)⟩

/-- `UnsafeWriteInt32` -/
def writeInt32 (v : BitVec 32) : Token :=
  if v + 32 ≤ 159 then ⟨1, v.setWidth 8, 0⟩ else tokenOf (formatOf v) v

/-- The msgpack rule: the smallest format that holds the value, unsigned formats for non-negative values. -/
def specInt32 (v : BitVec 32) : Token :=
  let i := v.toInt
  if -32 ≤ i ∧ i ≤ 127 then ⟨1, v.setWidth 8, 0⟩
  else if 128 ≤ i ∧ i ≤ 255 then ⟨2, 0xcc, v <<< 24⟩
  else if 256 ≤ i ∧ i ≤ 65535 then ⟨3, 0xcd, v <<< 16⟩
  else if 65536 ≤ i then ⟨5, 0xce, v⟩
  else if -128 ≤ i then ⟨2, 0xd0, v <<< 24⟩
  else if -32768 ≤ i then ⟨3, 0xd1, v <<< 16⟩
  else ⟨5, 0xd2, v⟩

theorem int32Formats_nonneg : ∀ b : Fin 32, int32Formats.getD b.val 0 =
    if b.val ≤ 8 then WU8 else if b.val ≤ 16 then WU16 else WU32 := by
  decide +kernel

theorem int32Formats_neg : ∀ b : Fin 32, int32Formats.getD (32 ||| b.val) 0 =
    if b.val ≤ 7 then WI8 else if b.val ≤ 15 then WI16 else WI32 := by
  decide +kernel

theorem formatOf_nonneg (v : BitVec 32) (h : v.msb = false) : formatOf v =
    if v < 0x100 then WU8 else if v < 0x10000 then WU16 else WU32 := by
  have hx : v ^^^ v.sshiftRight 31 = v := by bv_decide
  have hs : (v >>> 26) &&& 32 = 0 := by bv_decide
  have hlt : v < 0x80000000 := by bv_decide
  have hb : sigBits v.toNat < 32 := by
    have := (sigBits_le v.toNat 31).mpr (by simpa [BitVec.lt_def] using hlt)
    omega
  have ht := int32Formats_nonneg ⟨_, hb⟩
  unfold formatOf
  simp only [hx, hs]
  show int32Formats.getD (0 ||| sigBits v.toNat) 0 = _
  rw [Nat.zero_or]
  simp only at ht
  rw [ht]
  simp only [sigBits_le, BitVec.lt_def]
  rfl

theorem formatOf_neg (v : BitVec 32) (h : v.msb = true) : formatOf v =
    if ~~~v < 0x80 then WI8 else if ~~~v < 0x8000 then WI16 else WI32 := by
  have hx : v ^^^ v.sshiftRight 31 = ~~~v := by bv_decide
  have hs : (v >>> 26) &&& 32 = 32 := by bv_decide
  have hlt : ~~~v < 0x80000000 := by bv_decide
  have hb : sigBits (~~~v).toNat < 32 := by
    have := (sigBits_le (~~~v).toNat 31).mpr (by simpa [BitVec.lt_def] using hlt)
    omega
  have ht := int32Formats_neg ⟨_, hb⟩
  unfold formatOf
  simp only [hx, hs]
  show int32Formats.getD (32 ||| sigBits (~~~v).toNat) 0 = _
  simp only at ht
  rw [ht]
  simp only [sigBits_le, BitVec.lt_def]
  rfl

theorem tokenOf_WU8 (v : BitVec 32) : tokenOf WU8 v = ⟨2, 0xcc, v <<< 24⟩ := rfl
theorem tokenOf_WU16 (v : BitVec 32) : tokenOf WU16 v = ⟨3, 0xcd, v <<< 16⟩ := rfl
theorem tokenOf_WU32 (v : BitVec 32) : tokenOf WU32 v = ⟨5, 0xce, v⟩ := by simp [tokenOf, WU32]
theorem tokenOf_WI8 (v : BitVec 32) : tokenOf WI8 v = ⟨2, 0xd0, v <<< 24⟩ := rfl
theorem tokenOf_WI16 (v : BitVec 32) : tokenOf WI16 v = ⟨3, 0xd1, v <<< 16⟩ := rfl
theorem tokenOf_WI32 (v : BitVec 32) : tokenOf WI32 v = ⟨5, 0xd2, v⟩ := by simp [tokenOf, WI32]

theorem writeInt32_cases (v : BitVec 32) : writeInt32 v =
    if v + 32 ≤ 159 then ⟨1, v.setWidth 8, 0⟩
    else if v.msb = false then
      if v < 0x100 then ⟨2, 0xcc, v <<< 24⟩
      else if v < 0x10000 then ⟨3, 0xcd, v <<< 16⟩
      else ⟨5, 0xce, v⟩
    else
      if ~~~v < 0x80 then ⟨2, 0xd0, v <<< 24⟩
      else if ~~~v < 0x8000 then ⟨3, 0xd1, v <<< 16⟩
      else ⟨5, 0xd2, v⟩ := by
  rcases Bool.eq_false_or_eq_true v.msb with hm | hm
  · rw [writeInt32, formatOf_neg v hm]
    simp only [hm, apply_ite (tokenOf · v), tokenOf_WI8, tokenOf_WI16, tokenOf_WI32]
    simp
  · rw [writeInt32, formatOf_nonneg v hm]
    simp only [hm, apply_ite (tokenOf · v), tokenOf_WU8, tokenOf_WU16, tokenOf_WU32]
    simp

theorem writeInt32_eq_spec (v : BitVec 32) : writeInt32 v = specInt32 v := by
  have hi := BitVec.toInt_eq_toNat_cond v
  rw [writeInt32_cases, specInt32]
  rcases Bool.eq_false_or_eq_true v.msb with hm | hm
  · have hmn : v ≥ 0x80000000 := by bv_decide
    simp only [hm, Bool.true_eq_false, ↓reduceIte]
    repeat' split
    all_goals first | rfl | bv_omega
  · have hmn : v < 0x80000000 := by bv_decide
    simp only [hm, ↓reduceIte]
    repeat' split
    all_goals first | rfl | bv_omega

/-! ## Reader (MessagePackPrimitives.Read.cs)

`c` is the code byte, `p` the 8 bytes after it loaded big-endian. The fast path loads the first four of them;
the nine-byte formats take the cold path that loads all eight.
Entries are `len | shift << 4 | signExtend << 10`. -/

def R32U1 : BitVec 32 := 2 ||| (24 <<< 4)
def R32U2 : BitVec 32 := 3 ||| (16 <<< 4)
def R32U4 : BitVec 32 := 5 ||| (0 <<< 4)
def R32W8 : BitVec 32 := 9
def R32I1 : BitVec 32 := 2 ||| (24 <<< 4) ||| (56 <<< 10)
def R32I2 : BitVec 32 := 3 ||| (16 <<< 4) ||| (48 <<< 10)
def R32I4 : BitVec 32 := 5 ||| (0 <<< 4) ||| (32 <<< 10)

def int32ReadTable : Array (BitVec 32) := #[R32U1, R32U2, R32U4, R32W8, R32I1, R32I2, R32I4, R32W8]

/-- `value = (int)v; ok = v == value`: the 64-bit value is kept when narrowing to 32 bits loses nothing -/
def keep (v : BitVec 64) (len : Nat) : Option (BitVec 32 × Nat) :=
  if (v.setWidth 32).signExtend 64 = v then some (v.setWidth 32, len) else none

/-- `TryReadInt32` on a window of 9 or more; `none` is `TokenMismatch` -/
def readInt32 (c : BitVec 8) (p : BitVec 64) : Option (BitVec 32 × Nat) :=
  if c + 32 ≤ 159 then some (c.signExtend 32, 1)
  else
    let fmt : BitVec 32 := c.setWidth 32 - 0xcc
    if fmt > 7 then none
    else
      let e := int32ReadTable.getD fmt.toNat 0
      if e &&& 0xf = 9 then
        -- TryReadInt32NineByteToken
        let value := p.setWidth 32
        if (c = 0xd3 ∨ p.msb = false) ∧ value.signExtend 64 = p then some (value, 9) else none
      else
        let p4 : BitVec 32 := p.extractLsb' 32 32
        let sel := p4 >>> ((e >>> 4) &&& 0x3f).toNat
        let ext := ((e >>> 10) &&& 0x3f).toNat
        let v : BitVec 64 := (sel.setWidth 64 <<< ext).sshiftRight ext
        keep v (e &&& 0xf).toNat

def fits (v : BitVec 64) (len : Nat) : Option (BitVec 32 × Nat) :=
  if v.toInt < -2147483648 ∨ 2147483647 < v.toInt then none else some (v.setWidth 32, len)

/-- Every int format read at its own width and kept when the value is an int32 -/
def specReadInt32 (c : BitVec 8) (p : BitVec 64) : Option (BitVec 32 × Nat) :=
  if c ≤ 0x7f then some (c.setWidth 32, 1)
  else if c ≥ 0xe0 then some (c.signExtend 32, 1)
  else if c = 0xcc then fits ((p.extractLsb' 56 8).setWidth 64) 2
  else if c = 0xcd then fits ((p.extractLsb' 48 16).setWidth 64) 3
  else if c = 0xce then fits ((p.extractLsb' 32 32).setWidth 64) 5
  else if c = 0xcf then (if p.msb = true then none else fits p 9)
  else if c = 0xd0 then fits ((p.extractLsb' 56 8).signExtend 64) 2
  else if c = 0xd1 then fits ((p.extractLsb' 48 16).signExtend 64) 3
  else if c = 0xd2 then fits ((p.extractLsb' 32 32).signExtend 64) 5
  else if c = 0xd3 then fits p 9
  else none

/-- `fits` on the bit level: the value survives the round trip through 32 bits -/
theorem fits_eq (v : BitVec 64) (len : Nat) : fits v len = keep v len := by
  have hi := BitVec.toInt_eq_toNat_cond v
  have hiff : (v.setWidth 32).signExtend 64 = v ↔ ¬(v.toInt < -2147483648 ∨ 2147483647 < v.toInt) := by
    have h1 : (v.setWidth 32).signExtend 64 = v ↔ (v < 0x80000000 ∨ v ≥ 0xffffffff80000000) := by bv_decide
    rw [h1]
    constructor <;> intro h <;> bv_omega
  unfold fits keep
  by_cases h : (v.setWidth 32).signExtend 64 = v
  · simp only [h, hiff.mp h, ↓reduceIte]
  · have h' : v.toInt < -2147483648 ∨ 2147483647 < v.toInt := by
      by_cases g : v.toInt < -2147483648 ∨ 2147483647 < v.toInt
      · exact g
      · exact absurd (hiff.mpr g) h
    simp only [h, h', ↓reduceIte]

theorem keep_congr {a b : BitVec 64} {n : Nat} (h : a = b) : keep a n = keep b n := by rw [h]

theorem readInt32_eq_spec (c : BitVec 8) (p : BitVec 64) : readInt32 c p = specReadInt32 c p := by
  by_cases h0 : c = 0xcc
  · subst h0; simp [readInt32, specReadInt32, fits_eq, int32ReadTable, R32U1] <;> apply keep_congr <;> bv_decide
  by_cases h1 : c = 0xcd
  · subst h1; simp [readInt32, specReadInt32, fits_eq, int32ReadTable, R32U2] <;> apply keep_congr <;> bv_decide
  by_cases h2 : c = 0xce
  · subst h2; simp [readInt32, specReadInt32, fits_eq, int32ReadTable, R32U4] <;> apply keep_congr <;> bv_decide
  by_cases h3 : c = 0xcf
  · subst h3
    simp only [readInt32, specReadInt32, fits_eq]
    simp [int32ReadTable, R32W8]
    rcases Bool.eq_false_or_eq_true p.msb with h | h <;> simp [keep, h]
  by_cases h4 : c = 0xd0
  · subst h4; simp [readInt32, specReadInt32, fits_eq, int32ReadTable, R32I1] <;> apply keep_congr <;> bv_decide
  by_cases h5 : c = 0xd1
  · subst h5; simp [readInt32, specReadInt32, fits_eq, int32ReadTable, R32I2] <;> apply keep_congr <;> bv_decide
  by_cases h6 : c = 0xd2
  · subst h6; simp [readInt32, specReadInt32, fits_eq, int32ReadTable, R32I4] <;> apply keep_congr <;> bv_decide
  by_cases h7 : c = 0xd3
  · subst h7
    simp only [readInt32, specReadInt32, fits_eq]
    simp [int32ReadTable, R32W8, keep]
  by_cases hf : c + 32 ≤ 159
  · by_cases hp : c ≤ 0x7f
    · have : c.signExtend 32 = c.setWidth 32 := by bv_decide
      simp only [readInt32, specReadInt32, hf, hp, this, ↓reduceIte]
    · have hn : c ≥ 0xe0 := by bv_decide
      simp only [readInt32, specReadInt32, hf, hp, hn, ↓reduceIte]
  · have hfmt : c.setWidth 32 - 0xcc > 7 := by bv_decide
    have hp : ¬ c ≤ 0x7f := by bv_decide
    have hn : ¬ c ≥ 0xe0 := by bv_decide
    simp only [readInt32, specReadInt32, hf, hfmt, hp, hn, h0, h1, h2, h3, h4, h5, h6, h7, ↓reduceIte]

/-! ## Round trip -/

macro "rt_leaf" : tactic =>
  `(tactic| ((try simp only [Nat.reduceSub, Nat.reduceMul] at *); simp [specReadInt32, fits_eq, keep] <;> bv_decide))

/-- Reading back what the writer wrote: `p` is the 8 bytes after the code as the reader loads them, of which only
the token's own `len - 1` bytes are the writer's. -/
theorem int32_roundtrip (v : BitVec 32) (p : BitVec 64)
    (h : p.extractLsb' 32 32 >>> ((5 - (writeInt32 v).len) * 8) =
      (writeInt32 v).payload >>> ((5 - (writeInt32 v).len) * 8)) :
    readInt32 (writeInt32 v).code p = some (v, (writeInt32 v).len) := by
  rw [readInt32_eq_spec]
  rw [writeInt32_cases] at h ⊢
  by_cases hf : v + 32 ≤ 159
  · simp only [hf, ↓reduceIte] at h ⊢
    by_cases hp : v.setWidth 8 ≤ (0x7f : BitVec 8)
    · have : (v.setWidth 8).setWidth 32 = v := by bv_decide
      simp only [specReadInt32, hp, this, ↓reduceIte]
    · have hn : v.setWidth 8 ≥ (0xe0 : BitVec 8) := by bv_decide
      have : (v.setWidth 8).signExtend 32 = v := by bv_decide
      simp only [specReadInt32, hp, hn, this, ↓reduceIte]
  · simp only [hf, ↓reduceIte] at h ⊢
    by_cases hm : v.msb = false
    · simp only [hm] at h ⊢
      by_cases a : v < 0x100
      · simp only [a, ↓reduceIte] at h ⊢; rt_leaf
      by_cases b : v < 0x10000
      · simp only [a, b, ↓reduceIte] at h ⊢; rt_leaf
      · simp only [a, b, ↓reduceIte] at h ⊢; rt_leaf
    · simp only [hm] at h ⊢
      by_cases a : ~~~v < 0x80
      · simp only [a, ↓reduceIte] at h ⊢; rt_leaf
      by_cases b : ~~~v < 0x8000
      · simp only [a, b, ↓reduceIte] at h ⊢; rt_leaf
      · simp only [a, b, ↓reduceIte] at h ⊢; rt_leaf

/-! ## Int32 serialize lanes (Int32ElementCodec.WriteElements) -/

/-- fixint superlane gate `(v + 32) <= 159` (unsigned) is the fixint range -/
theorem fixLane_iff (v : BitVec 32) : v + 32 ≤ 159 ↔ -32 ≤ v.toInt ∧ v.toInt ≤ 127 := by
  have hi := BitVec.toInt_eq_toNat_cond v
  constructor <;> intro h <;> bv_omega

theorem fixLane_token (v : BitVec 32) (h : v + 32 ≤ 159) : writeInt32 v = ⟨1, v.setWidth 8, 0⟩ := by
  simp only [writeInt32, h, ↓reduceIte]

/-- wide superlane gate `(v + 32768) >= 98304` (unsigned): every element needs a 5-byte token -/
def wideLane (v : BitVec 32) : Prop := v + 32768 ≥ 98304

theorem wideLane_iff (v : BitVec 32) : wideLane v ↔ v.toInt < -32768 ∨ 65535 < v.toInt := by
  have hi := BitVec.toInt_eq_toNat_cond v
  unfold wideLane
  constructor <;> intro h <;> bv_omega

/-- sign-selected code `0xce ^ ((v >> 31) & 0x1c)` -/
def wideCode (v : BitVec 32) : BitVec 8 := (0xce ^^^ (v.sshiftRight 31 &&& 0x1c)).setWidth 8

theorem wideLane_token (v : BitVec 32) (h : wideLane v) : writeInt32 v = ⟨5, wideCode v, v⟩ := by
  unfold wideLane at h
  rw [writeInt32_cases]
  have hf : ¬ v + 32 ≤ 159 := by bv_decide
  rcases Bool.eq_false_or_eq_true v.msb with hm | hm
  · have a : ¬ ~~~v < 0x80 := by bv_decide
    have b : ¬ ~~~v < 0x8000 := by bv_decide
    have hc : wideCode v = 0xd2 := by unfold wideCode; bv_decide
    simp only [hf, hm, a, b, hc, ↓reduceIte, Bool.true_eq_false]
  · have a : ¬ v < 0x100 := by bv_decide
    have b : ¬ v < 0x10000 := by bv_decide
    have hc : wideCode v = 0xce := by unfold wideCode; bv_decide
    simp only [hf, hm, a, b, hc, ↓reduceIte]

/-- mid superlane gate (`IsMid8`): inside [-32768, 65535] and outside [-128, 255] -/
def midLane (v : BitVec 32) : Prop := v + 32768 ≤ 98303 ∧ v + 128 ≥ 384

theorem midLane_iff (v : BitVec 32) :
    midLane v ↔ (-32768 ≤ v.toInt ∧ v.toInt ≤ 65535) ∧ (v.toInt < -128 ∨ 255 < v.toInt) := by
  have hi := BitVec.toInt_eq_toNat_cond v
  unfold midLane
  constructor <;> intro h <;> bv_omega

/-- sign-selected code `0xcd ^ ((v >> 31) & 0x1c)` -/
def midCode (v : BitVec 32) : BitVec 8 := (0xcd ^^^ (v.sshiftRight 31 &&& 0x1c)).setWidth 8

/-- `EmitMid8`: the code, then the dword's low two bytes big-endian, is the scalar writer's token -/
theorem midLane_token (v : BitVec 32) (h : midLane v) : writeInt32 v = ⟨3, midCode v, v <<< 16⟩ := by
  unfold midLane at h
  rw [writeInt32_cases]
  have hf : ¬ v + 32 ≤ 159 := by bv_decide
  rcases Bool.eq_false_or_eq_true v.msb with hm | hm
  · have a : ¬ ~~~v < 0x80 := by bv_decide
    have b : ~~~v < 0x8000 := by bv_decide
    have hc : midCode v = 0xd1 := by unfold midCode; bv_decide
    simp only [hf, hm, a, b, hc, ↓reduceIte, Bool.true_eq_false]
  · have a : ¬ v < 0x100 := by bv_decide
    have b : v < 0x10000 := by bv_decide
    have hc : midCode v = 0xcd := by unfold midCode; bv_decide
    simp only [hf, hm, a, b, hc, ↓reduceIte]

/-- the three superlanes never overlap, so the order the tiers probe them in does not matter -/
theorem lanes_disjoint (v : BitVec 32) :
    ¬(v + 32 ≤ 159 ∧ wideLane v) ∧ ¬(v + 32 ≤ 159 ∧ midLane v) ∧ ¬(wideLane v ∧ midLane v) := by
  unfold wideLane midLane
  bv_decide

/-! ## Int32 decode lanes (Int32ElementCodec.ReadElements) -/

/-- fixint decode gate `(c + 0x20) <= 0x9f`, value by sign extension -/
theorem fixDecode (c : BitVec 8) (p : BitVec 64) (h : c + 0x20 ≤ 0x9f) :
    readInt32 c p = some (c.signExtend 32, 1) := by
  simp only [readInt32, h, ↓reduceIte]

/-- the per-token condition of every wide decode gate (`TryDecodeWide16`'s `ok && !uintOverflow`): `p.msb` is
the top bit of the first payload byte, the sign of the dword the gather produces -/
def wideAccept (c : BitVec 8) (p : BitVec 64) : Prop :=
  (c = 0xd2 ∨ c = 0xce) ∧ ¬(c = 0xce ∧ p.msb = true)

theorem wideAccept_iff (c : BitVec 8) (p : BitVec 64) :
    wideAccept c p ↔ readInt32 c p = some (p.extractLsb' 32 32, 5) := by
  rw [readInt32_eq_spec]
  unfold wideAccept
  by_cases hce : c = 0xce
  · subst hce
    rcases Bool.eq_false_or_eq_true p.msb with h | h <;> simp [specReadInt32, fits_eq, keep, h] <;> bv_decide
  by_cases hd2 : c = 0xd2
  · subst hd2; simp [specReadInt32, fits_eq, keep] <;> bv_decide
  unfold specReadInt32
  repeat' split
  all_goals simp_all [fits]

/-- AVX2 gate: 6 codes at window bytes 0, 5, .., 25; a payload's sign is the top bit of the byte after its code -/
theorem gate256 (ce d2 msb : BitVec 32) :
    ((ce ||| d2) &&& 0x2108421 = 0x2108421 ∧ ((ce &&& 0x2108421) <<< 1) &&& msb = 0) ↔
      ∀ t, t < 6 → laneOk ce d2 msb (5 * t) (5 * t + 1) := by
  constructor
  · intro h t ht
    have : t = 0 ∨ t = 1 ∨ t = 2 ∨ t = 3 ∨ t = 4 ∨ t = 5 := by omega
    rcases this with rfl | rfl | rfl | rfl | rfl | rfl <;> (unfold laneOk; bv_decide)
  · intro h
    have h0 := h 0 (by omega); have h1 := h 1 (by omega); have h2 := h 2 (by omega)
    have h3 := h 3 (by omega); have h4 := h 4 (by omega); have h5 := h 5 (by omega)
    unfold laneOk at h0 h1 h2 h3 h4 h5
    bv_decide

/-- SSSE3 gate: the same at 128 bits, 3 codes at window bytes 0, 5, 10 -/
theorem gate128 (ce d2 msb : BitVec 32) :
    ((ce ||| d2) &&& 0x421 = 0x421 ∧ ((ce &&& 0x421) <<< 1) &&& msb = 0) ↔
      ∀ t, t < 3 → laneOk ce d2 msb (5 * t) (5 * t + 1) := by
  constructor
  · intro h t ht
    have : t = 0 ∨ t = 1 ∨ t = 2 := by omega
    rcases this with rfl | rfl | rfl <;> (unfold laneOk; bv_decide)
  · intro h
    have h0 := h 0 (by omega); have h1 := h 1 (by omega); have h2 := h 2 (by omega)
    unfold laneOk at h0 h1 h2
    bv_decide

/-- AVX-512 gate, one dword lane: `c` is the token's code, replicated across the lane by the code gather, and
`val` the gathered value. `isInt32 | isUInt32` is all ones and `isUInt32 & val` is non-negative exactly when
the token is accepted. -/
theorem gate512_lane (c : BitVec 8) (val : BitVec 32) :
    let c4 : BitVec 32 := c ++ c ++ c ++ c
    let isInt32 : BitVec 32 := if c4 = 0xd2d2d2d2 then -1 else 0
    let isUInt32 : BitVec 32 := if c4 = 0xcececece then -1 else 0
    (isInt32 ||| isUInt32 = -1 ∧ (0 : BitVec 32).sle (isUInt32 &&& val) = true) ↔
      ((c = 0xd2 ∨ c = 0xce) ∧ ¬(c = 0xce ∧ val.msb = true)) := by
  bv_decide

/-- mid gate: a 0xcd or 0xd1 code at every third byte from 0 to 21 -/
theorem midGate (mid : BitVec 32) : mid &&& 0x249249 = 0x249249 ↔ ∀ t, t < 8 → mid.getLsbD (3 * t) = true := by
  constructor
  · intro h t ht
    have : t = 0 ∨ t = 1 ∨ t = 2 ∨ t = 3 ∨ t = 4 ∨ t = 5 ∨ t = 6 ∨ t = 7 := by omega
    rcases this with rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl <;> bv_decide
  · intro h
    have h0 := h 0 (by omega); have h1 := h 1 (by omega); have h2 := h 2 (by omega)
    have h3 := h 3 (by omega); have h4 := h 4 (by omega); have h5 := h 5 (by omega)
    have h6 := h 6 (by omega); have h7 := h 7 (by omega)
    bv_decide

/-- `TryDecodeMid8` on one dword `b0 | b1 << 8 | code << 16`: bit 4 of the code tells 0xd1 from 0xcd, an int16
keeps its sign extension and a uint16 only its low word -/
def midValue (dw : BitVec 32) : BitVec 32 :=
  let signExtended := (dw <<< 16).sshiftRight 16
  let isInt16 := (dw <<< 11).sshiftRight 31
  signExtended &&& (isInt16 ||| 0x0000ffff)

/-- A token the mid gate accepts decodes to what the scalar reader returns, whatever its payload (a non-minimal
payload included) and whatever the shuffle leaves in the dword's top byte. -/
theorem midDecode (c top : BitVec 8) (p : BitVec 64) (h : c = 0xcd ∨ c = 0xd1) :
    readInt32 c p = some (midValue (top ++ c ++ p.extractLsb' 48 16), 3) := by
  rw [readInt32_eq_spec]
  rcases h with rfl | rfl <;> simp [specReadInt32, fits_eq, keep, midValue] <;> bv_decide

/-! ## Axiom audit -/

#print axioms writeInt32_eq_spec
#print axioms readInt32_eq_spec
#print axioms int32_roundtrip
#print axioms midLane_iff
#print axioms midLane_token
#print axioms wideLane_token
#print axioms wideAccept_iff
#print axioms midDecode

end MessagePack.Int32Lanes
