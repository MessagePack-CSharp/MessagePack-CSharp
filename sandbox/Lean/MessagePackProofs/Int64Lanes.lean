/-
A model of the int64 / uint64 integer paths, checked with Lean 4.36.0 (core only, no Mathlib):

  cd sandbox/Lean && lake build

(Lean 4.36.0; `lake` needs no network, the project has no dependencies.) The other files of the project
follow the same pattern: Int32Lanes, Timestamp, Slack (writers), DecodeBounds (readers), Headers and Tokens
(lengths and counts off the wire). Vectors.lean prints what the models
compute, for tests/MessagePack.Tests/LeanModelVectorTests.cs to compare with the C#.

What is proved, for every 64-bit input (2^64 values, not reachable by enumeration):

  writeInt64_eq_spec    the branchless table writer (UnsafeWriteInt64) picks the smallest msgpack format
  readInt64_eq_spec     the branchless table reader (TryReadInt64, 9-byte window) equals the per-format switch
  int64_roundtrip       reading what the writer wrote returns the value and the token length, whatever bytes
                        follow the token in the buffer
  fixLane_* wideLane_*  the SIMD superlane gates of Int64ElementCodec select exactly the value ranges their
                        comments name, and the token a lane emits is the scalar writer's token
  wideAccept_iff        the wide decode gate accepts a token exactly when the scalar reader reads it as a
                        9-byte token with the same value
  gate512 / gate256     the movemask forms of that gate are the per-token condition
  avx2_wide_gate_sound  a passing AVX2 gate over a 32-byte window means the scalar reader reads three 9-byte
                        tokens there, with the values the gather takes
  the uint64 counterparts (writeUInt64_eq_spec, readUInt64_eq_spec, uint64_roundtrip, u*Lane_*, u*Decode)

What is NOT proved (premises): that this file transcribes the C# faithfully (tables, constants and
expressions are copied by hand from MessagePackPrimitives.Write.cs / .Read.cs and
PrimitiveCollectionFormatters.ElementCodecs.cs, and nothing ties the two together), the instruction semantics
(lzcnt, vpmovqb truncation, vpmovsxbq, movemask, the vector compares), the shuffle / permute tables that move
the bytes (data-independent, so one tagged input checks them), buffer bounds and reservation slack, and the
short-buffer paths.

Every `bv_decide` call adds an axiom of its own (`<theorem>._native.bv_decide.ax_n`): the SAT solver's
certificate is checked by compiled Lean code, not replayed in the kernel. The audit at the end lists them;
the range theorems (`fixLane_iff`, `wideLane_iff`) and the table lemmas use the standard axioms only.
-/
import Std.Tactic.BVDecide

namespace MessagePack.Int64Lanes

/-! ## Writer (MessagePackPrimitives.Write.cs)

Table entries are `len | header << 8`, exactly as the C# constants pack them. -/

def WU8 : BitVec 32 := 2 ||| (0xcc <<< 8)
def WU16 : BitVec 32 := 3 ||| (0xcd <<< 8)
def WU32 : BitVec 32 := 5 ||| (0xce <<< 8)
def WU64 : BitVec 32 := 9 ||| (0xcf <<< 8)
def WI8 : BitVec 32 := 2 ||| (0xd0 <<< 8)
def WI16 : BitVec 32 := 3 ||| (0xd1 <<< 8)
def WI32 : BitVec 32 := 5 ||| (0xd2 <<< 8)
def WI64 : BitVec 32 := 9 ||| (0xd3 <<< 8)

/-- `Int64Formats`: index = `((value >>> 57) & 64) | significantBits(value ^ (value >> 63))` -/
def int64Formats : Array (BitVec 32) := #[
  WU8, WU8, WU8, WU8, WU8, WU8, WU8, WU8, WU8,
  WU16, WU16, WU16, WU16, WU16, WU16, WU16, WU16,
  WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32,
  WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64,
  WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64,
  WI8, WI8, WI8, WI8, WI8, WI8, WI8, WI8,
  WI16, WI16, WI16, WI16, WI16, WI16, WI16, WI16,
  WI32, WI32, WI32, WI32, WI32, WI32, WI32, WI32, WI32, WI32, WI32, WI32, WI32, WI32, WI32, WI32,
  WI64, WI64, WI64, WI64, WI64, WI64, WI64, WI64, WI64, WI64, WI64, WI64, WI64, WI64, WI64, WI64,
  WI64, WI64, WI64, WI64, WI64, WI64, WI64, WI64, WI64, WI64, WI64, WI64, WI64, WI64, WI64, WI64]

/-- `64 - BitOperations.LeadingZeroCount(x)` -/
def sigBits (n : Nat) : Nat := if n = 0 then 0 else n.log2 + 1

theorem sigBits_le (n k : Nat) : sigBits n ≤ k ↔ n < 2 ^ k := by
  unfold sigBits
  split
  · next h => subst h; simp [Nat.two_pow_pos]
  · next h => rw [Nat.add_one_le_iff]; exact Nat.log2_lt h

/-- What a write leaves in the buffer: `len` bytes are the token, `code` is the first, and `payload` is the
big-endian qword stored right after it (only its top `len - 1` bytes belong to the token). -/
structure Token where
  len : Nat
  code : BitVec 8
  payload : BitVec 64
deriving DecidableEq

def formatOf (v : BitVec 64) : BitVec 32 :=
  let x := v ^^^ v.sshiftRight 63
  let bits := sigBits x.toNat
  let idx := ((v >>> 57) &&& 64).toNat ||| bits
  int64Formats.getD idx 0

def tokenOf (e : BitVec 32) (v : BitVec 64) : Token :=
  let len := (e &&& 0xff).toNat
  ⟨len, (e >>> 8).setWidth 8, v <<< ((9 - len) * 8)⟩

/-- `UnsafeWriteInt64` -/
def writeInt64 (v : BitVec 64) : Token :=
  if v + 32 ≤ 159 then ⟨1, v.setWidth 8, 0⟩ else tokenOf (formatOf v) v

/-- The msgpack rule: the smallest format that holds the value, unsigned formats for non-negative values. -/
def specInt64 (v : BitVec 64) : Token :=
  let i := v.toInt
  if -32 ≤ i ∧ i ≤ 127 then ⟨1, v.setWidth 8, 0⟩
  else if 128 ≤ i ∧ i ≤ 255 then ⟨2, 0xcc, v <<< 56⟩
  else if 256 ≤ i ∧ i ≤ 65535 then ⟨3, 0xcd, v <<< 48⟩
  else if 65536 ≤ i ∧ i ≤ 4294967295 then ⟨5, 0xce, v <<< 32⟩
  else if 4294967296 ≤ i then ⟨9, 0xcf, v⟩
  else if -128 ≤ i then ⟨2, 0xd0, v <<< 56⟩
  else if -32768 ≤ i then ⟨3, 0xd1, v <<< 48⟩
  else if -2147483648 ≤ i then ⟨5, 0xd2, v <<< 32⟩
  else ⟨9, 0xd3, v⟩

theorem int64Formats_nonneg : ∀ b : Fin 64, int64Formats.getD b.val 0 =
    if b.val ≤ 8 then WU8 else if b.val ≤ 16 then WU16 else if b.val ≤ 32 then WU32 else WU64 := by
  decide +kernel

theorem int64Formats_neg : ∀ b : Fin 64, int64Formats.getD (64 ||| b.val) 0 =
    if b.val ≤ 7 then WI8 else if b.val ≤ 15 then WI16 else if b.val ≤ 31 then WI32 else WI64 := by
  decide +kernel

theorem formatOf_nonneg (v : BitVec 64) (h : v.msb = false) : formatOf v =
    if v < 0x100 then WU8 else if v < 0x10000 then WU16 else if v < 0x100000000 then WU32 else WU64 := by
  have hx : v ^^^ v.sshiftRight 63 = v := by bv_decide
  have hs : (v >>> 57) &&& 64 = 0 := by bv_decide
  have hlt : v < 0x8000000000000000 := by bv_decide
  have hb : sigBits v.toNat < 64 := by
    have := (sigBits_le v.toNat 63).mpr (by simpa [BitVec.lt_def] using hlt)
    omega
  have ht := int64Formats_nonneg ⟨_, hb⟩
  unfold formatOf
  simp only [hx, hs]
  show int64Formats.getD (0 ||| sigBits v.toNat) 0 = _
  rw [Nat.zero_or]
  simp only at ht
  rw [ht]
  simp only [sigBits_le, BitVec.lt_def]
  rfl

theorem formatOf_neg (v : BitVec 64) (h : v.msb = true) : formatOf v =
    if ~~~v < 0x80 then WI8 else if ~~~v < 0x8000 then WI16 else if ~~~v < 0x80000000 then WI32 else WI64 := by
  have hx : v ^^^ v.sshiftRight 63 = ~~~v := by bv_decide
  have hs : (v >>> 57) &&& 64 = 64 := by bv_decide
  have hlt : ~~~v < 0x8000000000000000 := by bv_decide
  have hb : sigBits (~~~v).toNat < 64 := by
    have := (sigBits_le (~~~v).toNat 63).mpr (by simpa [BitVec.lt_def] using hlt)
    omega
  have ht := int64Formats_neg ⟨_, hb⟩
  unfold formatOf
  simp only [hx, hs]
  show int64Formats.getD (64 ||| sigBits (~~~v).toNat) 0 = _
  simp only at ht
  rw [ht]
  simp only [sigBits_le, BitVec.lt_def]
  rfl

theorem tokenOf_WU8 (v : BitVec 64) : tokenOf WU8 v = ⟨2, 0xcc, v <<< 56⟩ := rfl
theorem tokenOf_WU16 (v : BitVec 64) : tokenOf WU16 v = ⟨3, 0xcd, v <<< 48⟩ := rfl
theorem tokenOf_WU32 (v : BitVec 64) : tokenOf WU32 v = ⟨5, 0xce, v <<< 32⟩ := rfl
theorem tokenOf_WU64 (v : BitVec 64) : tokenOf WU64 v = ⟨9, 0xcf, v⟩ := by simp [tokenOf, WU64]
theorem tokenOf_WI8 (v : BitVec 64) : tokenOf WI8 v = ⟨2, 0xd0, v <<< 56⟩ := rfl
theorem tokenOf_WI16 (v : BitVec 64) : tokenOf WI16 v = ⟨3, 0xd1, v <<< 48⟩ := rfl
theorem tokenOf_WI32 (v : BitVec 64) : tokenOf WI32 v = ⟨5, 0xd2, v <<< 32⟩ := rfl
theorem tokenOf_WI64 (v : BitVec 64) : tokenOf WI64 v = ⟨9, 0xd3, v⟩ := by simp [tokenOf, WI64]

theorem writeInt64_cases (v : BitVec 64) : writeInt64 v =
    if v + 32 ≤ 159 then ⟨1, v.setWidth 8, 0⟩
    else if v.msb = false then
      if v < 0x100 then ⟨2, 0xcc, v <<< 56⟩
      else if v < 0x10000 then ⟨3, 0xcd, v <<< 48⟩
      else if v < 0x100000000 then ⟨5, 0xce, v <<< 32⟩
      else ⟨9, 0xcf, v⟩
    else
      if ~~~v < 0x80 then ⟨2, 0xd0, v <<< 56⟩
      else if ~~~v < 0x8000 then ⟨3, 0xd1, v <<< 48⟩
      else if ~~~v < 0x80000000 then ⟨5, 0xd2, v <<< 32⟩
      else ⟨9, 0xd3, v⟩ := by
  rcases Bool.eq_false_or_eq_true v.msb with hm | hm
  · rw [writeInt64, formatOf_neg v hm]
    simp only [hm, apply_ite (tokenOf · v), tokenOf_WI8, tokenOf_WI16, tokenOf_WI32, tokenOf_WI64]
    simp
  · rw [writeInt64, formatOf_nonneg v hm]
    simp only [hm, apply_ite (tokenOf · v), tokenOf_WU8, tokenOf_WU16, tokenOf_WU32, tokenOf_WU64]
    simp

set_option maxHeartbeats 2000000 in
theorem writeInt64_eq_spec (v : BitVec 64) : writeInt64 v = specInt64 v := by
  have hi := BitVec.toInt_eq_toNat_cond v
  rw [writeInt64_cases, specInt64]
  rcases Bool.eq_false_or_eq_true v.msb with hm | hm
  · have hmn : v ≥ 0x8000000000000000 := by bv_decide
    simp only [hm, Bool.true_eq_false, ↓reduceIte]
    repeat' split
    all_goals first | rfl | bv_omega
  · have hmn : v < 0x8000000000000000 := by bv_decide
    simp only [hm, ↓reduceIte]
    repeat' split
    all_goals first | rfl | bv_omega

/-! ## Reader (MessagePackPrimitives.Read.cs)

`c` is the code byte, `p` the 8 bytes after it loaded big-endian (the fast path of a window of 9 or more).
Entries are `len | shift << 4 | signExtend << 10 | isUInt64 << 16`. -/

def R64U1 : BitVec 32 := 2 ||| (56 <<< 4)
def R64U2 : BitVec 32 := 3 ||| (48 <<< 4)
def R64U4 : BitVec 32 := 5 ||| (32 <<< 4)
def R64U8 : BitVec 32 := 9 ||| (0 <<< 4) ||| (1 <<< 16)
def R64I1 : BitVec 32 := 2 ||| (56 <<< 4) ||| (56 <<< 10)
def R64I2 : BitVec 32 := 3 ||| (48 <<< 4) ||| (48 <<< 10)
def R64I4 : BitVec 32 := 5 ||| (32 <<< 4) ||| (32 <<< 10)
def R64I8 : BitVec 32 := 9 ||| (0 <<< 4)

def int64ReadTable : Array (BitVec 32) := #[R64U1, R64U2, R64U4, R64U8, R64I1, R64I2, R64I4, R64I8]

/-- `TryReadInt64`, the fixint front and the table path; `none` is `TokenMismatch` -/
def readInt64 (c : BitVec 8) (p : BitVec 64) : Option (BitVec 64 × Nat) :=
  if c + 32 ≤ 159 then some (c.signExtend 64, 1)
  else
    let fmt : BitVec 32 := c.setWidth 32 - 0xcc
    if fmt > 7 then none
    else
      let e := int64ReadTable.getD fmt.toNat 0
      let sel := p >>> ((e >>> 4) &&& 0x3f).toNat
      let ext := ((e >>> 10) &&& 0x3f).toNat
      let v := (sel <<< ext).sshiftRight ext
      let len := (e &&& 0xf).toNat
      if e >>> 16 = 0 ∨ v.msb = false then some (v, len) else none

/-- The per-format switch (`TryReadInt64ShortBuffer` given enough bytes), with the fixint ranges spelled out -/
def specReadInt64 (c : BitVec 8) (p : BitVec 64) : Option (BitVec 64 × Nat) :=
  if c ≤ 0x7f then some (c.setWidth 64, 1)
  else if c ≥ 0xe0 then some (c.signExtend 64, 1)
  else if c = 0xcc then some ((p.extractLsb' 56 8).setWidth 64, 2)
  else if c = 0xcd then some ((p.extractLsb' 48 16).setWidth 64, 3)
  else if c = 0xce then some ((p.extractLsb' 32 32).setWidth 64, 5)
  else if c = 0xcf then (if p.msb = true then none else some (p, 9))
  else if c = 0xd0 then some ((p.extractLsb' 56 8).signExtend 64, 2)
  else if c = 0xd1 then some ((p.extractLsb' 48 16).signExtend 64, 3)
  else if c = 0xd2 then some ((p.extractLsb' 32 32).signExtend 64, 5)
  else if c = 0xd3 then some (p, 9)
  else none

theorem readInt64_eq_spec (c : BitVec 8) (p : BitVec 64) : readInt64 c p = specReadInt64 c p := by
  by_cases h0 : c = 0xcc
  · subst h0; simp [readInt64, specReadInt64, int64ReadTable, R64U1] <;> bv_decide
  by_cases h1 : c = 0xcd
  · subst h1; simp [readInt64, specReadInt64, int64ReadTable, R64U2] <;> bv_decide
  by_cases h2 : c = 0xce
  · subst h2; simp [readInt64, specReadInt64, int64ReadTable, R64U4] <;> bv_decide
  by_cases h3 : c = 0xcf
  · subst h3
    rcases Bool.eq_false_or_eq_true p.msb with h | h <;>
      simp [readInt64, specReadInt64, int64ReadTable, R64U8, h]
  by_cases h4 : c = 0xd0
  · subst h4; simp [readInt64, specReadInt64, int64ReadTable, R64I1] <;> bv_decide
  by_cases h5 : c = 0xd1
  · subst h5; simp [readInt64, specReadInt64, int64ReadTable, R64I2] <;> bv_decide
  by_cases h6 : c = 0xd2
  · subst h6; simp [readInt64, specReadInt64, int64ReadTable, R64I4] <;> bv_decide
  by_cases h7 : c = 0xd3
  · subst h7; simp [readInt64, specReadInt64, int64ReadTable, R64I8] <;> bv_decide
  by_cases hf : c + 32 ≤ 159
  · by_cases hp : c ≤ 0x7f
    · have : c.signExtend 64 = c.setWidth 64 := by bv_decide
      simp only [readInt64, specReadInt64, hf, hp, this, ↓reduceIte]
    · have hn : c ≥ 0xe0 := by bv_decide
      simp only [readInt64, specReadInt64, hf, hp, hn, ↓reduceIte]
  · have hfmt : c.setWidth 32 - 0xcc > 7 := by bv_decide
    have hp : ¬ c ≤ 0x7f := by bv_decide
    have hn : ¬ c ≥ 0xe0 := by bv_decide
    simp only [readInt64, specReadInt64, hf, hfmt, hp, hn, h0, h1, h2, h3, h4, h5, h6, h7, ↓reduceIte]

/-! ## Round trip -/

macro "rt_leaf" : tactic =>
  `(tactic| ((try simp only [Nat.reduceSub, Nat.reduceMul] at *); simp [specReadInt64] <;> bv_decide))

/-- Reading back what the writer wrote: `p` is the 8 bytes after the code as the reader loads them, of which only
the token's own `len - 1` bytes are the writer's (the rest belongs to whatever follows in the buffer). -/
theorem int64_roundtrip (v p : BitVec 64)
    (h : p >>> ((9 - (writeInt64 v).len) * 8) = (writeInt64 v).payload >>> ((9 - (writeInt64 v).len) * 8)) :
    readInt64 (writeInt64 v).code p = some (v, (writeInt64 v).len) := by
  rw [readInt64_eq_spec]
  rw [writeInt64_cases] at h ⊢
  by_cases hf : v + 32 ≤ 159
  · simp only [hf, ↓reduceIte] at h ⊢
    by_cases hp : v.setWidth 8 ≤ (0x7f : BitVec 8)
    · have : (v.setWidth 8).setWidth 64 = v := by bv_decide
      simp only [specReadInt64, hp, this, ↓reduceIte]
    · have hn : v.setWidth 8 ≥ (0xe0 : BitVec 8) := by bv_decide
      have : (v.setWidth 8).signExtend 64 = v := by bv_decide
      simp only [specReadInt64, hp, hn, this, ↓reduceIte]
  · simp only [hf, ↓reduceIte] at h ⊢
    by_cases hm : v.msb = false
    · simp only [hm] at h ⊢
      by_cases a : v < 0x100
      · simp only [a, ↓reduceIte] at h ⊢; rt_leaf
      by_cases b : v < 0x10000
      · simp only [a, b, ↓reduceIte] at h ⊢; rt_leaf
      by_cases c : v < 0x100000000
      · simp only [a, b, c, ↓reduceIte] at h ⊢; rt_leaf
      · simp only [a, b, c, ↓reduceIte] at h ⊢; rt_leaf
    · simp only [hm] at h ⊢
      by_cases a : ~~~v < 0x80
      · simp only [a, ↓reduceIte] at h ⊢; rt_leaf
      by_cases b : ~~~v < 0x8000
      · simp only [a, b, ↓reduceIte] at h ⊢; rt_leaf
      by_cases c : ~~~v < 0x80000000
      · simp only [a, b, c, ↓reduceIte] at h ⊢; rt_leaf
      · simp only [a, b, c, ↓reduceIte] at h ⊢; rt_leaf

/-! ## Int64 serialize lanes (Int64ElementCodec.WriteElements) -/

/-- fixint superlane gate `(v + 32) <= 159` (unsigned) is the fixint range -/
theorem fixLane_iff (v : BitVec 64) : v + 32 ≤ 159 ↔ -32 ≤ v.toInt ∧ v.toInt ≤ 127 := by
  have hi := BitVec.toInt_eq_toNat_cond v
  constructor <;> intro h <;> bv_omega

/-- ... and the lane's truncating narrow is the scalar writer's token -/
theorem fixLane_token (v : BitVec 64) (h : v + 32 ≤ 159) : writeInt64 v = ⟨1, v.setWidth 8, 0⟩ := by
  simp only [writeInt64, h, ↓reduceIte]

/-- wide superlane gate `(v + 2147483648) >= 6442450944` (unsigned) -/
def wideLane (v : BitVec 64) : Prop := v + 0x80000000 ≥ 0x180000000

theorem wideLane_iff (v : BitVec 64) : wideLane v ↔ v.toInt < -2147483648 ∨ 4294967295 < v.toInt := by
  have hi := BitVec.toInt_eq_toNat_cond v
  unfold wideLane
  constructor <;> intro h <;> bv_omega

/-- sign-selected code `0xcf ^ ((v >> 63) & 0x1c)` -/
def wideCode (v : BitVec 64) : BitVec 8 := (0xcf ^^^ (v.sshiftRight 63 &&& 0x1c)).setWidth 8

/-- a wide lane's token (sign-selected code, the value as the payload) is the scalar writer's token -/
theorem wideLane_token (v : BitVec 64) (h : wideLane v) : writeInt64 v = ⟨9, wideCode v, v⟩ := by
  unfold wideLane at h
  rw [writeInt64_cases]
  have hf : ¬ v + 32 ≤ 159 := by bv_decide
  rcases Bool.eq_false_or_eq_true v.msb with hm | hm
  · have a : ¬ ~~~v < 0x80 := by bv_decide
    have b : ¬ ~~~v < 0x8000 := by bv_decide
    have c : ¬ ~~~v < 0x80000000 := by bv_decide
    have hc : wideCode v = 0xd3 := by unfold wideCode; bv_decide
    simp only [hf, hm, a, b, c, hc, ↓reduceIte, Bool.true_eq_false]
  · have a : ¬ v < 0x100 := by bv_decide
    have b : ¬ v < 0x10000 := by bv_decide
    have c : ¬ v < 0x100000000 := by bv_decide
    have hc : wideCode v = 0xcf := by unfold wideCode; bv_decide
    simp only [hf, hm, a, b, c, hc, ↓reduceIte]

/-- `WeaveWide3` selects the code with a compare mask instead of the arithmetic shift -/
theorem wideCode_cmp (v : BitVec 64) :
    ((0xcf : BitVec 64) ^^^ ((if v.slt 0 then -1 else 0) &&& 0x1c)).setWidth 8 = wideCode v := by
  unfold wideCode
  bv_decide

/-- the Vector256 tier reduces two vectors with an unsigned max / min before the gate -/
theorem fixLane_max (a b : BitVec 64) :
    (if a + 32 < b + 32 then b + 32 else a + 32) ≤ 159 ↔ a + 32 ≤ 159 ∧ b + 32 ≤ 159 := by
  bv_decide

theorem wideLane_min (a b : BitVec 64) :
    (if b + 0x80000000 < a + 0x80000000 then b + 0x80000000 else a + 0x80000000) ≥ 0x180000000 ↔
      wideLane a ∧ wideLane b := by
  unfold wideLane
  bv_decide

/-! ## Int64 decode lanes (Int64ElementCodec.ReadElements) -/

/-- fixint decode gate `(c + 0x20) <= 0x9f`, value by sign extension (vpmovsxbq) -/
theorem fixDecode (c : BitVec 8) (p : BitVec 64) (h : c + 0x20 ≤ 0x9f) :
    readInt64 c p = some (c.signExtend 64, 1) := by
  simp only [readInt64, h, ↓reduceIte]

/-- the per-token condition of every wide decode gate (`TryDecodeWide8`'s `ok && !overflow`) -/
def wideAccept (c : BitVec 8) (p : BitVec 64) : Prop :=
  (c = 0xd3 ∨ c = 0xcf) ∧ ¬(c = 0xcf ∧ p.msb = true)

theorem wideAccept_iff (c : BitVec 8) (p : BitVec 64) : wideAccept c p ↔ readInt64 c p = some (p, 9) := by
  rw [readInt64_eq_spec]
  unfold wideAccept
  by_cases hcf : c = 0xcf
  · subst hcf
    rcases Bool.eq_false_or_eq_true p.msb with h | h <;> simp [specReadInt64, h]
  by_cases hd3 : c = 0xd3
  · subst hd3; simp [specReadInt64]
  unfold specReadInt64
  repeat' split
  all_goals simp_all

/-- one token of a wide decode window, on the three movemasks: its code is 0xcf or 0xd3, and a 0xcf token's
payload has a clear sign bit -/
def laneOk {w : Nat} (cf d3 neg : BitVec w) (code sign : Nat) : Prop :=
  (cf.getLsbD code ∨ d3.getLsbD code) ∧ ¬(cf.getLsbD code ∧ neg.getLsbD sign)

/-- AVX-512 gate: lane t of the three 8-bit masks is token t (lanes 0-6) -/
theorem gate512 (cf d3 neg : BitVec 64) :
    ((cf ||| d3) &&& 0x7f = 0x7f ∧ cf &&& neg &&& 0x7f = 0) ↔ ∀ t, t < 7 → laneOk cf d3 neg t t := by
  constructor
  · intro h t ht
    have : t = 0 ∨ t = 1 ∨ t = 2 ∨ t = 3 ∨ t = 4 ∨ t = 5 ∨ t = 6 := by omega
    rcases this with rfl | rfl | rfl | rfl | rfl | rfl | rfl <;> (unfold laneOk; bv_decide)
  · intro h
    have h0 := h 0 (by omega); have h1 := h 1 (by omega); have h2 := h 2 (by omega)
    have h3 := h 3 (by omega); have h4 := h 4 (by omega); have h5 := h 5 (by omega)
    have h6 := h 6 (by omega)
    unfold laneOk at h0 h1 h2 h3 h4 h5 h6
    bv_decide

/-- AVX2 gate: codes at window bytes 0, 9, 18; a payload's sign is the top bit of the byte after its code -/
theorem gate256 (cf d3 msb : BitVec 32) :
    ((cf ||| d3) &&& 0x40201 = 0x40201 ∧ ((cf &&& 0x40201) <<< 1) &&& msb = 0) ↔
      ∀ t, t < 3 → laneOk cf d3 msb (9 * t) (9 * t + 1) := by
  constructor
  · intro h t ht
    have : t = 0 ∨ t = 1 ∨ t = 2 := by omega
    rcases this with rfl | rfl | rfl <;> (unfold laneOk; bv_decide)
  · intro h
    have h0 := h 0 (by omega); have h1 := h 1 (by omega); have h2 := h 2 (by omega)
    unfold laneOk at h0 h1 h2
    bv_decide

/-- big-endian qword at byte `i` of a window -/
def be64 (w : Nat → BitVec 8) (i : Nat) : BitVec 64 :=
  w i ++ w (i + 1) ++ w (i + 2) ++ w (i + 3) ++ w (i + 4) ++ w (i + 5) ++ w (i + 6) ++ w (i + 7)

theorem be64_msb (w : Nat → BitVec 8) (i : Nat) : (be64 w i).msb = (w i).msb := by
  unfold be64
  generalize w i = b0, w (i + 1) = b1, w (i + 2) = b2, w (i + 3) = b3, w (i + 4) = b4, w (i + 5) = b5,
    w (i + 6) = b6, w (i + 7) = b7
  bv_decide

/-- The AVX2 gate end to end. `hcf` / `hd3` / `hmsb` state what the three movemasks hold. Each accepted token
is 9 bytes, so the scalar reader started at byte 0 visits exactly the offsets 0, 9, 18. -/
theorem avx2_wide_gate_sound (w : Nat → BitVec 8) (cf d3 msb : BitVec 32)
    (hcf : ∀ i, i < 32 → cf.getLsbD i = decide (w i = 0xcf))
    (hd3 : ∀ i, i < 32 → d3.getLsbD i = decide (w i = 0xd3))
    (hmsb : ∀ i, i < 32 → msb.getLsbD i = (w i).msb)
    (hg : (cf ||| d3) &&& 0x40201 = 0x40201 ∧ ((cf &&& 0x40201) <<< 1) &&& msb = 0) :
    ∀ t, t < 3 → readInt64 (w (9 * t)) (be64 w (9 * t + 1)) = some (be64 w (9 * t + 1), 9) := by
  intro t ht
  have h := (gate256 cf d3 msb).mp hg t ht
  rw [← wideAccept_iff]
  unfold laneOk at h
  rw [hcf _ (by omega), hd3 _ (by omega), hmsb _ (by omega)] at h
  unfold wideAccept
  rw [be64_msb]
  simpa [or_comm] using h

/-! ## UInt64 (UnsafeWriteUInt64, TryReadUInt64, UInt64ElementCodec) -/

def uint64Formats : Array (BitVec 32) := #[
  WU8, WU8, WU8, WU8, WU8, WU8, WU8, WU8, WU8,
  WU16, WU16, WU16, WU16, WU16, WU16, WU16, WU16,
  WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32, WU32,
  WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64,
  WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64, WU64]

def writeUInt64 (v : BitVec 64) : Token :=
  if v ≤ 0x7f then ⟨1, v.setWidth 8, 0⟩ else tokenOf (uint64Formats.getD (sigBits v.toNat) 0) v

theorem uint64Formats_spec : ∀ b : Fin 65, uint64Formats.getD b.val 0 =
    if b.val ≤ 8 then WU8 else if b.val ≤ 16 then WU16 else if b.val ≤ 32 then WU32 else WU64 := by
  decide +kernel

theorem writeUInt64_cases (v : BitVec 64) : writeUInt64 v =
    if v ≤ 0x7f then ⟨1, v.setWidth 8, 0⟩
    else if v < 0x100 then ⟨2, 0xcc, v <<< 56⟩
    else if v < 0x10000 then ⟨3, 0xcd, v <<< 48⟩
    else if v < 0x100000000 then ⟨5, 0xce, v <<< 32⟩
    else ⟨9, 0xcf, v⟩ := by
  have hb : sigBits v.toNat < 65 := by
    have := (sigBits_le v.toNat 64).mpr v.isLt
    omega
  have ht := uint64Formats_spec ⟨_, hb⟩
  simp only at ht
  rw [writeUInt64, ht]
  simp only [sigBits_le, BitVec.lt_def, apply_ite (tokenOf · v), tokenOf_WU8, tokenOf_WU16, tokenOf_WU32,
    tokenOf_WU64]
  rfl

def specUInt64 (v : BitVec 64) : Token :=
  let n := v.toNat
  if n ≤ 127 then ⟨1, v.setWidth 8, 0⟩
  else if n ≤ 255 then ⟨2, 0xcc, v <<< 56⟩
  else if n ≤ 65535 then ⟨3, 0xcd, v <<< 48⟩
  else if n ≤ 4294967295 then ⟨5, 0xce, v <<< 32⟩
  else ⟨9, 0xcf, v⟩

theorem writeUInt64_eq_spec (v : BitVec 64) : writeUInt64 v = specUInt64 v := by
  rw [writeUInt64_cases, specUInt64]
  repeat' split
  all_goals first | rfl | bv_omega

/-- `TryReadUInt64`: `Int64ReadTable` reused, the sign predicate flipped -/
def readUInt64 (c : BitVec 8) (p : BitVec 64) : Option (BitVec 64 × Nat) :=
  if c ≤ 0x7f then some (c.setWidth 64, 1)
  else
    let fmt : BitVec 32 := c.setWidth 32 - 0xcc
    if fmt > 7 then none
    else
      let e := int64ReadTable.getD fmt.toNat 0
      let sel := p >>> ((e >>> 4) &&& 0x3f).toNat
      let ext := ((e >>> 10) &&& 0x3f).toNat
      let v := (sel <<< ext).sshiftRight ext
      let len := (e &&& 0xf).toNat
      if e >>> 16 ≠ 0 ∨ v.msb = false then some (v, len) else none

def nonNeg (v : BitVec 64) (len : Nat) : Option (BitVec 64 × Nat) :=
  if v.msb = false then some (v, len) else none

def specReadUInt64 (c : BitVec 8) (p : BitVec 64) : Option (BitVec 64 × Nat) :=
  if c ≤ 0x7f then some (c.setWidth 64, 1)
  else if c = 0xcc then some ((p.extractLsb' 56 8).setWidth 64, 2)
  else if c = 0xcd then some ((p.extractLsb' 48 16).setWidth 64, 3)
  else if c = 0xce then some ((p.extractLsb' 32 32).setWidth 64, 5)
  else if c = 0xcf then some (p, 9)
  else if c = 0xd0 then nonNeg ((p.extractLsb' 56 8).signExtend 64) 2
  else if c = 0xd1 then nonNeg ((p.extractLsb' 48 16).signExtend 64) 3
  else if c = 0xd2 then nonNeg ((p.extractLsb' 32 32).signExtend 64) 5
  else if c = 0xd3 then nonNeg p 9
  else none

theorem readUInt64_eq_spec (c : BitVec 8) (p : BitVec 64) : readUInt64 c p = specReadUInt64 c p := by
  by_cases h0 : c = 0xcc
  · subst h0; simp [readUInt64, specReadUInt64, int64ReadTable, R64U1] <;> bv_decide
  by_cases h1 : c = 0xcd
  · subst h1; simp [readUInt64, specReadUInt64, int64ReadTable, R64U2] <;> bv_decide
  by_cases h2 : c = 0xce
  · subst h2; simp [readUInt64, specReadUInt64, int64ReadTable, R64U4] <;> bv_decide
  by_cases h3 : c = 0xcf
  · subst h3; simp [readUInt64, specReadUInt64, int64ReadTable, R64U8]
  by_cases h4 : c = 0xd0
  · subst h4
    rcases Bool.eq_false_or_eq_true ((p.extractLsb' 56 8).signExtend 64).msb with h | h <;>
      simp [readUInt64, specReadUInt64, nonNeg, int64ReadTable, R64I1, h] <;> bv_decide
  by_cases h5 : c = 0xd1
  · subst h5
    rcases Bool.eq_false_or_eq_true ((p.extractLsb' 48 16).signExtend 64).msb with h | h <;>
      simp [readUInt64, specReadUInt64, nonNeg, int64ReadTable, R64I2, h] <;> bv_decide
  by_cases h6 : c = 0xd2
  · subst h6
    rcases Bool.eq_false_or_eq_true ((p.extractLsb' 32 32).signExtend 64).msb with h | h <;>
      simp [readUInt64, specReadUInt64, nonNeg, int64ReadTable, R64I4, h] <;> bv_decide
  by_cases h7 : c = 0xd3
  · subst h7
    rcases Bool.eq_false_or_eq_true p.msb with h | h <;>
      simp [readUInt64, specReadUInt64, nonNeg, int64ReadTable, R64I8, h]
  by_cases hp : c ≤ 0x7f
  · simp only [readUInt64, specReadUInt64, hp, ↓reduceIte]
  · have hfmt : c.setWidth 32 - 0xcc > 7 := by bv_decide
    simp only [readUInt64, specReadUInt64, hfmt, hp, h0, h1, h2, h3, h4, h5, h6, h7, ↓reduceIte]

macro "urt_leaf" : tactic =>
  `(tactic| ((try simp only [Nat.reduceSub, Nat.reduceMul] at *); simp [specReadUInt64] <;> bv_decide))

theorem uint64_roundtrip (v p : BitVec 64)
    (h : p >>> ((9 - (writeUInt64 v).len) * 8) = (writeUInt64 v).payload >>> ((9 - (writeUInt64 v).len) * 8)) :
    readUInt64 (writeUInt64 v).code p = some (v, (writeUInt64 v).len) := by
  rw [readUInt64_eq_spec]
  rw [writeUInt64_cases] at h ⊢
  by_cases hf : v ≤ 0x7f
  · simp only [hf, ↓reduceIte] at h ⊢
    have hp : v.setWidth 8 ≤ (0x7f : BitVec 8) := by bv_decide
    have : (v.setWidth 8).setWidth 64 = v := by bv_decide
    simp only [specReadUInt64, hp, this, ↓reduceIte]
  · simp only [hf, ↓reduceIte] at h ⊢
    by_cases a : v < 0x100
    · simp only [a, ↓reduceIte] at h ⊢; urt_leaf
    by_cases b : v < 0x10000
    · simp only [a, b, ↓reduceIte] at h ⊢; urt_leaf
    by_cases c : v < 0x100000000
    · simp only [a, b, c, ↓reduceIte] at h ⊢; urt_leaf
    · simp only [a, b, c, ↓reduceIte] at h ⊢; urt_leaf

/-! ## UInt64 lanes -/

theorem ufixLane_token (v : BitVec 64) (h : v ≤ 127) : writeUInt64 v = ⟨1, v.setWidth 8, 0⟩ := by
  simp only [writeUInt64, h, ↓reduceIte]

theorem uwideLane_token (v : BitVec 64) (h : v ≥ 4294967296) : writeUInt64 v = ⟨9, 0xcf, v⟩ := by
  rw [writeUInt64_cases]
  have hf : ¬ v ≤ 0x7f := by bv_decide
  have a : ¬ v < 0x100 := by bv_decide
  have b : ¬ v < 0x10000 := by bv_decide
  have c : ¬ v < 0x100000000 := by bv_decide
  simp only [hf, a, b, c, ↓reduceIte]

theorem ufixDecode (c : BitVec 8) (p : BitVec 64) (h : c ≤ 0x7f) : readUInt64 c p = some (c.setWidth 64, 1) := by
  simp only [readUInt64, h, ↓reduceIte]

/-- The uint64 wide decode gates test for 0xcf alone. Not an equivalence: a non-negative 0xd3 token is valid
for a ulong target and takes the scalar reader. -/
theorem uwideDecode (p : BitVec 64) : readUInt64 0xcf p = some (p, 9) := by
  rw [readUInt64_eq_spec]; simp [specReadUInt64]

/-! ## Axiom audit -/

#print axioms writeInt64_eq_spec
#print axioms readInt64_eq_spec
#print axioms int64_roundtrip
#print axioms fixLane_iff
#print axioms wideLane_iff
#print axioms wideLane_token
#print axioms wideAccept_iff
#print axioms avx2_wide_gate_sound
#print axioms writeUInt64_eq_spec
#print axioms readUInt64_eq_spec
#print axioms uint64_roundtrip

end MessagePack.Int64Lanes
