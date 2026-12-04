/-
The structural token reader and the count-based walks built on it: skipping a value and finding a message
boundary without decoding, on input nobody has validated yet.

  table_eq             all 256 entries of `SingleByteTokenTable` are what the format says for their code
  readToken_*          `TryReadToken` (fixint branch, fixstr branch, table, slow tail) reports the payload
                       length, child count and token size the format defines, for every code and length field
  spec_bounds          a payload length is a u32 and a child count at most twice a u32, so the long outputs
                       cannot wrap
  spec_rate            values opened per header byte: at most (2^33 - 2) / 5, by map32
  scanner_no_wrap      the scanner's outstanding-value counter, on its own: safe over a message of up to 4 GiB
  scanner_bound_tight  and no further: 5 GiB of map32 headers open 2^63 - 2^31 values, and more would wrap
  span_no_wrap         MessagePackBoundaryScanner as it is now, with `MaxOutstandingValues` tested after each
                       span: the counter cannot wrap for an input of any size
  minimum_message_size_no_wrap   nor can `MinimumMessageSize`
  skip_no_wrap         ReadBufferExtensions.Skip, which has no such test: safe for inputs of up to 8 GiB

The scanner got its test because of scanner_bound_tight: the size cap, 64 MiB by default, stops a hostile stream
long before 5 GiB, but MaxBufferedMessageSize may be long.MaxValue ("buffer without a bound"), and then nothing
did. A wrapped count makes the walk lose track of the values still outstanding and place the boundary wrongly;
it does not touch memory. Skip walks a buffer that is already in memory, so its input is bounded by what the
caller holds; 8 GiB of adversarial headers in one buffer is left as it was.

The table is copied from the C# source; LeanModelVectorTests compares `readToken` with `TryReadToken` on every
code. The walk theorems are over the natural numbers (standard axioms only); the per-token facts use bv_decide.
-/
import Std.Tactic.BVDecide

namespace MessagePack.Tokens

/-! ## One token, structurally (MessagePackPrimitives.TryReadToken) -/

/-- `SingleByteTokenTable`, copied row by row: bit 0 = a one-byte token, bits 1-5 = payload length,
bits 6-10 = child value count (fixmap entries already doubled); zero = a multi-byte header or 0xc1 -/
def singleByteTokenTable : Array (BitVec 16) := #[
  0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001,
  0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001,
  0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001,
  0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001,
  0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001,
  0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001,
  0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001,
  0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001,
  0x0001, 0x0081, 0x0101, 0x0181, 0x0201, 0x0281, 0x0301, 0x0381, 0x0401, 0x0481, 0x0501, 0x0581, 0x0601, 0x0681, 0x0701, 0x0781,
  0x0001, 0x0041, 0x0081, 0x00c1, 0x0101, 0x0141, 0x0181, 0x01c1, 0x0201, 0x0241, 0x0281, 0x02c1, 0x0301, 0x0341, 0x0381, 0x03c1,
  0x0001, 0x0003, 0x0005, 0x0007, 0x0009, 0x000b, 0x000d, 0x000f, 0x0011, 0x0013, 0x0015, 0x0017, 0x0019, 0x001b, 0x001d, 0x001f,
  0x0021, 0x0023, 0x0025, 0x0027, 0x0029, 0x002b, 0x002d, 0x002f, 0x0031, 0x0033, 0x0035, 0x0037, 0x0039, 0x003b, 0x003d, 0x003f,
  0x0001, 0x0000, 0x0001, 0x0001, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0009, 0x0011, 0x0003, 0x0005, 0x0009, 0x0011,
  0x0003, 0x0005, 0x0009, 0x0011, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
  0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001,
  0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001, 0x0001]

/-- what `TryReadToken` reports; `ok = false` is TokenMismatch -/
structure Token where
  ok : Bool
  /-- opaque bytes that follow the token -/
  payload : BitVec 64
  /-- values an array or map opens, map entries counted twice -/
  children : BitVec 64
  /-- the token itself: code byte, length field, ext type byte -/
  size : BitVec 8

/-- the multi-byte headers (`TryReadTokenSlow`), on a window that holds the whole header; `f` is the four bytes
after the code, big-endian -/
def readTokenSlow (c : BitVec 8) (f : BitVec 32) : Token :=
  let u8 : BitVec 64 := (f >>> 24).setWidth 64
  let u16 : BitVec 64 := (f >>> 16).setWidth 64
  let u32 : BitVec 64 := f.setWidth 64
  if c = 0xd4 ∨ c = 0xd5 ∨ c = 0xd6 ∨ c = 0xd7 ∨ c = 0xd8 then ⟨true, (1 : BitVec 64) <<< (c - 0xd4), 0, 2⟩
  else if c = 0xd9 ∨ c = 0xc4 then ⟨true, u8, 0, 2⟩
  else if c = 0xda ∨ c = 0xc5 then ⟨true, u16, 0, 3⟩
  else if c = 0xdb ∨ c = 0xc6 then ⟨true, u32, 0, 5⟩
  else if c = 0xc7 then ⟨true, u8, 0, 3⟩
  else if c = 0xc8 then ⟨true, u16, 0, 4⟩
  else if c = 0xc9 then ⟨true, u32, 0, 6⟩
  else if c = 0xdc then ⟨true, 0, u16, 3⟩
  else if c = 0xdd then ⟨true, 0, u32, 5⟩
  else if c = 0xde then ⟨true, 0, 2 * u16, 3⟩
  else if c = 0xdf then ⟨true, 0, 2 * u32, 5⟩
  else ⟨false, 0, 0, 0⟩

/-- `TryReadToken`: the fixint branch, the fixstr branch, the table, then the slow tail -/
def readToken (c : BitVec 8) (f : BitVec 32) : Token :=
  if c + 32 ≤ 159 then ⟨true, 0, 0, 1⟩
  else if c - 0xa0 < 0x20 then ⟨true, (c &&& 0x1f).setWidth 64, 0, 1⟩
  else
    let entry : BitVec 32 := (singleByteTokenTable.getD c.toNat 0).setWidth 32
    if entry &&& 1 ≠ 0 then ⟨true, ((entry >>> 1) &&& 31).setWidth 64, (entry >>> 6).setWidth 64, 1⟩
    else readTokenSlow c f

/-- The msgpack format, code by code: what follows each token and what it opens. -/
def specToken (c : BitVec 8) (f : BitVec 32) : Token :=
  let u8 : BitVec 64 := (f >>> 24).setWidth 64
  let u16 : BitVec 64 := (f >>> 16).setWidth 64
  let u32 : BitVec 64 := f.setWidth 64
  if c ≤ 0x7f ∨ c ≥ 0xe0 then ⟨true, 0, 0, 1⟩                               -- positive / negative fixint
  else if c ≤ 0x8f then ⟨true, 0, 2 * (c &&& 0x0f).setWidth 64, 1⟩          -- fixmap
  else if c ≤ 0x9f then ⟨true, 0, (c &&& 0x0f).setWidth 64, 1⟩              -- fixarray
  else if c ≤ 0xbf then ⟨true, (c &&& 0x1f).setWidth 64, 0, 1⟩              -- fixstr
  else if c = 0xc0 ∨ c = 0xc2 ∨ c = 0xc3 then ⟨true, 0, 0, 1⟩               -- nil, false, true
  else if c = 0xc1 then ⟨false, 0, 0, 0⟩                                    -- never used
  else if c = 0xc4 ∨ c = 0xd9 then ⟨true, u8, 0, 2⟩                         -- bin8, str8
  else if c = 0xc5 ∨ c = 0xda then ⟨true, u16, 0, 3⟩                        -- bin16, str16
  else if c = 0xc6 ∨ c = 0xdb then ⟨true, u32, 0, 5⟩                        -- bin32, str32
  else if c = 0xc7 then ⟨true, u8, 0, 3⟩                                    -- ext8
  else if c = 0xc8 then ⟨true, u16, 0, 4⟩                                   -- ext16
  else if c = 0xc9 then ⟨true, u32, 0, 6⟩                                   -- ext32
  else if c = 0xca ∨ c = 0xce ∨ c = 0xd2 then ⟨true, 4, 0, 1⟩               -- float32, uint32, int32
  else if c = 0xcb ∨ c = 0xcf ∨ c = 0xd3 then ⟨true, 8, 0, 1⟩               -- float64, uint64, int64
  else if c = 0xcc ∨ c = 0xd0 then ⟨true, 1, 0, 1⟩                          -- uint8, int8
  else if c = 0xcd ∨ c = 0xd1 then ⟨true, 2, 0, 1⟩                          -- uint16, int16
  else if c = 0xd4 then ⟨true, 1, 0, 2⟩                                     -- fixext1
  else if c = 0xd5 then ⟨true, 2, 0, 2⟩                                     -- fixext2
  else if c = 0xd6 then ⟨true, 4, 0, 2⟩                                     -- fixext4
  else if c = 0xd7 then ⟨true, 8, 0, 2⟩                                     -- fixext8
  else if c = 0xd8 then ⟨true, 16, 0, 2⟩                                    -- fixext16
  else if c = 0xdc then ⟨true, 0, u16, 3⟩                                   -- array16
  else if c = 0xdd then ⟨true, 0, u32, 5⟩                                   -- array32
  else if c = 0xde then ⟨true, 0, 2 * u16, 3⟩                               -- map16
  else ⟨true, 0, 2 * u32, 5⟩                                                -- map32

/-- the table, as a function of the code -/
def tableEntry (c : BitVec 8) : BitVec 16 :=
  if c ≤ 0x7f ∨ c ≥ 0xe0 then 1
  else if c ≤ 0x8f then 1 ||| ((2 * (c &&& 0x0f).setWidth 16) <<< 6)
  else if c ≤ 0x9f then 1 ||| ((c &&& 0x0f).setWidth 16 <<< 6)
  else if c ≤ 0xbf then 1 ||| ((c &&& 0x1f).setWidth 16 <<< 1)
  else if c = 0xc0 ∨ c = 0xc2 ∨ c = 0xc3 then 1
  else if c = 0xca ∨ c = 0xce ∨ c = 0xd2 then 1 ||| (4 <<< 1)
  else if c = 0xcb ∨ c = 0xcf ∨ c = 0xd3 then 1 ||| (8 <<< 1)
  else if c = 0xcc ∨ c = 0xd0 then 1 ||| (1 <<< 1)
  else if c = 0xcd ∨ c = 0xd1 then 1 ||| (2 <<< 1)
  else 0

theorem table_eq : ∀ i : Fin 256, singleByteTokenTable.getD i.val 0 = tableEntry (BitVec.ofNat 8 i.val) := by
  decide +kernel

theorem table_lookup (c : BitVec 8) : singleByteTokenTable.getD c.toNat 0 = tableEntry c := by
  have h := table_eq ⟨c.toNat, c.isLt⟩
  simpa using h

/-- `TryReadToken` reports what the format says, for every code and every length field. -/
theorem readToken_ok (c : BitVec 8) (f : BitVec 32) : (readToken c f).ok = (specToken c f).ok := by
  simp only [readToken, readTokenSlow, specToken, table_lookup, tableEntry, apply_ite Token.ok]
  bv_decide

theorem readToken_payload (c : BitVec 8) (f : BitVec 32) : (readToken c f).payload = (specToken c f).payload := by
  simp only [readToken, readTokenSlow, specToken, table_lookup, tableEntry, apply_ite Token.payload]
  bv_decide

theorem readToken_children (c : BitVec 8) (f : BitVec 32) :
    (readToken c f).children = (specToken c f).children := by
  simp only [readToken, readTokenSlow, specToken, table_lookup, tableEntry, apply_ite Token.children]
  bv_decide

theorem readToken_size (c : BitVec 8) (f : BitVec 32) : (readToken c f).size = (specToken c f).size := by
  simp only [readToken, readTokenSlow, specToken, table_lookup, tableEntry, apply_ite Token.size]
  bv_decide

/-! ## Bounds on one token -/

/-- the long outputs always hold their value: a payload is a u32, a child count at most twice a u32 -/
theorem spec_bounds (c : BitVec 8) (f : BitVec 32) :
    (specToken c f).payload ≤ 0xffffffff ∧ (specToken c f).children ≤ 0x1fffffffe ∧
      (specToken c f).size ≤ 6 ∧ ((specToken c f).ok = true → 1 ≤ (specToken c f).size) := by
  simp only [specToken, apply_ite Token.payload, apply_ite Token.children, apply_ite Token.size,
    apply_ite Token.ok]
  bv_decide

/-- how many values a token can open, by the bytes of its header -/
theorem spec_opens (c : BitVec 8) (f : BitVec 32) :
    (specToken c f).children = 0 ∨
      ((specToken c f).size = 1 ∧ (specToken c f).children ≤ 30) ∨
      ((specToken c f).size = 3 ∧ (specToken c f).children ≤ 131070) ∨
      ((specToken c f).size = 5 ∧ (specToken c f).children ≤ 8589934590) := by
  simp only [specToken, apply_ite Token.children, apply_ite Token.size]
  bv_decide

/-- the same when a 32-bit count has passed the int check (`ReadArrayHeader` / `ReadMapHeader`, as Skip uses) -/
theorem spec_opens_int (c : BitVec 8) (f : BitVec 32) (hf : f ≤ 0x7fffffff) :
    (specToken c f).children = 0 ∨
      ((specToken c f).size = 1 ∧ (specToken c f).children ≤ 30) ∨
      ((specToken c f).size = 3 ∧ (specToken c f).children ≤ 131070) ∨
      ((specToken c f).size = 5 ∧ (specToken c f).children ≤ 4294967294) := by
  simp only [specToken, apply_ite Token.children, apply_ite Token.size]
  bv_decide

/-- values opened per header byte: at most (2^33 - 2) / 5, reached by map32 -/
theorem spec_rate (c : BitVec 8) (f : BitVec 32) :
    (specToken c f).children.toNat ≤ 1717986918 * (specToken c f).size.toNat := by
  rcases spec_opens c f with h | ⟨hs, h⟩ | ⟨hs, h⟩ | ⟨hs, h⟩
  · rw [h]; simp
  all_goals
    have h' := BitVec.le_def.mp h
    simp only [BitVec.reduceToNat] at h'
    rw [hs]
    simp only [BitVec.reduceToNat]
    omega

theorem spec_rate_int (c : BitVec 8) (f : BitVec 32) (hf : f ≤ 0x7fffffff) :
    (specToken c f).children.toNat ≤ 858993459 * (specToken c f).size.toNat := by
  rcases spec_opens_int c f hf with h | ⟨hs, h⟩ | ⟨hs, h⟩ | ⟨hs, h⟩
  · rw [h]; simp
  all_goals
    have h' := BitVec.le_def.mp h
    simp only [BitVec.reduceToNat] at h'
    rw [hs]
    simp only [BitVec.reduceToNat]
    omega

/-! ## The count-based walk (MessagePackBoundaryScanner, ReadBufferExtensions.Skip)

Both walks keep one counter of outstanding values: it starts at 1, each token takes 1 off and adds the values it
opens. The counts come off the wire, so the question is whether a hostile stream can wrap the `long`. -/

structure Step where
  /-- header bytes of the token -/
  size : Nat
  /-- values it opens -/
  children : Nat

def headerBytes : List Step → Nat
  | [] => 0
  | s :: rest => s.size + headerBytes rest

/-- everything the tokens opened: the counter is at most 1 plus this -/
def opened : List Step → Nat
  | [] => 0
  | s :: rest => s.children + opened rest

theorem opened_le (rate : Nat) (steps : List Step) (h : ∀ s ∈ steps, s.children ≤ rate * s.size) :
    opened steps ≤ rate * headerBytes steps := by
  induction steps with
  | nil => simp [opened, headerBytes]
  | cons s rest ih =>
    have hs := h s (List.mem_cons_self ..)
    have hrest := ih (fun t ht => h t (List.mem_cons_of_mem _ ht))
    have hadd : rate * (s.size + headerBytes rest) = rate * s.size + rate * headerBytes rest := Nat.mul_add ..
    simp only [opened, headerBytes]
    omega

/-- The scanner (long counts straight from `TryReadToken`): over a message of up to 4 GiB, the counter and
`MinimumMessageSize = consumed + pendingPayloadBytes + remainingValues` stay below 2^63. -/
theorem scanner_no_wrap (steps : List Step) (messageBytes : Nat)
    (h : ∀ s ∈ steps, s.children ≤ 1717986918 * s.size) (hb : headerBytes steps ≤ messageBytes)
    (hm : messageBytes ≤ 4294967296) :
    messageBytes + 4294967295 + (1 + opened steps) < 2 ^ 63 := by
  have ho := opened_le 1717986918 steps h
  have hmul : 1717986918 * headerBytes steps ≤ 1717986918 * 4294967296 := Nat.mul_le_mul_left _ (by omega)
  omega

/-- Skip (int counts from `ReadArrayHeader` / `ReadMapHeader`): over an input of up to 8 GiB the counter stays
below 2^63. -/
theorem skip_no_wrap (steps : List Step) (inputBytes : Nat)
    (h : ∀ s ∈ steps, s.children ≤ 858993459 * s.size) (hb : headerBytes steps ≤ inputBytes)
    (hm : inputBytes ≤ 8589934592) : 1 + opened steps < 2 ^ 63 := by
  have ho := opened_le 858993459 steps h
  have hmul : 858993459 * headerBytes steps ≤ 858993459 * 8589934592 := Nat.mul_le_mul_left _ (by omega)
  omega

/-- the bound is not slack: 2^30 map32 headers, each claiming 2^32 - 1 entries, are 5 GiB of input and open
2^63 - 2^31 values; a little more would wrap an unguarded counter -/
theorem scanner_bound_tight : 1717986918 * (5 * 2 ^ 30) = 2 ^ 63 - 2 ^ 31 := by decide

/-- The scanner's guard, `remaining > MaxOutstandingValues` (2^62) tested after each span. A span is below 2^31
bytes, and a header that straddles two spans is read on its own after the test (at most 6 bytes, opening at most
2^33 - 2 values). So the count enters a span at no more than 2^62 + 2^33, and from there one span plus one
straddling header cannot take it to 2^63: with the guard the counter never wraps, whatever the input's size. -/
theorem span_no_wrap (steps : List Step) (start : Nat)
    (h : ∀ s ∈ steps, s.children ≤ 1717986918 * s.size) (hb : headerBytes steps ≤ 2147483647 + 6)
    (hs : start ≤ 2 ^ 62 + 2 ^ 33) : start + opened steps < 2 ^ 63 := by
  have ho := opened_le 1717986918 steps h
  have hmul : 1717986918 * headerBytes steps ≤ 1717986918 * (2147483647 + 6) := Nat.mul_le_mul_left _ hb
  omega

/-- and `MinimumMessageSize = consumed + pendingPayloadBytes + remainingValues` does not wrap either, for any
buffered sequence below 2^61 bytes -/
theorem minimum_message_size_no_wrap (consumed pending remaining : Nat) (hc : consumed ≤ 2 ^ 61)
    (hp : pending ≤ 4294967295) (hr : remaining ≤ 2 ^ 62 + 2 ^ 33) : consumed + pending + remaining < 2 ^ 63 := by
  omega

/-- the guard refuses nothing a real input could be: a count above 2^62 needs more than 2^62 further bytes -/
theorem guard_refuses_only_the_impossible (remaining bytesToCome : Nat) (h : remaining ≤ bytesToCome)
    (hb : bytesToCome ≤ 2 ^ 62) : remaining ≤ 2 ^ 62 := by
  omega

/-! ## Axiom audit -/

#print axioms readToken_children
#print axioms spec_rate
#print axioms scanner_no_wrap
#print axioms skip_no_wrap
#print axioms span_no_wrap

end MessagePack.Tokens
