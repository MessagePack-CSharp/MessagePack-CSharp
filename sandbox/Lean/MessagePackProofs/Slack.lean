/-
The region reservation of the integer element codecs (PrimitiveCollectionFormatters.ElementCodecs.cs).

`WriteElements` reserves `regionElements * maxLen + slack` bytes for a region and then writes with unchecked
stores, tracking only `written`. A superlane's vector stores are wider than the tokens they produce, so a
store can reach past its own token run; the code comments argue case by case that each one lands inside the
reservation. This file states that argument once for every order in which the lanes can fire:

  region_in_bounds     if every step advances `written` by at most `maxLen` per element it consumes, and its
                       stores reach at most `maxLen` per element plus `slack` past `written`, then no store of
                       any sequence of steps leaves the reservation
  int64_in_bounds      the int64 / uint64 steps (maxLen 9, slack 1 = WeaveSlack.Token9Vbmi512)
  int32_in_bounds      the int32 steps (maxLen 5, slack 2 = WeaveSlack.Token5Avx2)
  *_slack_needed       with one byte less slack, a wide weave that ends a region writes past it

Each step is (elements consumed, bytes `written` advances by, bytes past `written` its stores reach), read off
the stores in the source. Those triples are the premise: the proof is about the arithmetic over them, and
tests/MessagePack.Tests/WeaveSlackTests.cs is what checks the compiled stores (with canaries, on the tier
the machine runs). Standard axioms only.
-/

namespace MessagePack.Slack

structure Step where
  /-- elements the step consumes -/
  consume : Nat
  /-- bytes it adds to `written` -/
  advance : Nat
  /-- how far past `written` its stores reach -/
  extent : Nat
deriving DecidableEq

/-- A step that stays within the worst case of the elements it consumes, up to `slack` bytes of overhang -/
def Step.ok (maxLen slack : Nat) (s : Step) : Prop :=
  s.advance ≤ maxLen * s.consume ∧ s.extent ≤ maxLen * s.consume + slack

/-- every store of a run of steps starting at `written` ends inside `reserved` bytes -/
def inBounds (reserved : Nat) : Nat → List Step → Prop
  | _, [] => True
  | written, s :: rest => written + s.extent ≤ reserved ∧ inBounds reserved (written + s.advance) rest

def consumed : List Step → Nat
  | [] => 0
  | s :: rest => s.consume + consumed rest

theorem in_bounds_from (maxLen slack region : Nat) (steps : List Step) :
    ∀ written done, (∀ s ∈ steps, s.ok maxLen slack) → written ≤ maxLen * done →
      done + consumed steps ≤ region → inBounds (maxLen * region + slack) written steps := by
  induction steps with
  | nil => intros; trivial
  | cons s rest ih =>
    intro written done hok hw hr
    have hs := hok s (List.mem_cons_self ..)
    have hrest : ∀ t ∈ rest, t.ok maxLen slack := fun t ht => hok t (List.mem_cons_of_mem _ ht)
    unfold consumed at hr
    have hadd : maxLen * (done + s.consume) = maxLen * done + maxLen * s.consume := Nat.mul_add ..
    have hle : maxLen * (done + s.consume) ≤ maxLen * region := Nat.mul_le_mul_left _ (by omega)
    unfold Step.ok at hs
    refine ⟨by omega, ih (written + s.advance) (done + s.consume) hrest (by omega) (by omega)⟩

/-- No store of a region leaves its reservation, whatever the order of the steps. -/
theorem region_in_bounds (maxLen slack region : Nat) (steps : List Step)
    (hok : ∀ s ∈ steps, s.ok maxLen slack) (hr : consumed steps ≤ region) :
    inBounds (maxLen * region + slack) 0 steps :=
  in_bounds_from maxLen slack region steps 0 0 hok (by omega) (by omega)

/-! ## int64 / uint64 (Int64ElementCodec, UInt64ElementCodec): 9 bytes per element, slack 1 -/

/-- `MessagePackPrimitives.MaxInt64Length` -/
def maxInt64Length : Nat := 9
/-- `WeaveSlack.Token9Vbmi512SecondStore` -/
def token9Vbmi512SecondStore : Nat := 9
/-- `WeaveSlack.Token9Vbmi512` -/
def token9Vbmi512 : Nat := 1

/-- fixint superlane: one 8-byte store (512 tier) or 8 single bytes (256 tier) -/
def fix8 : Step := ⟨8, 8, 8⟩
/-- wide superlane, VBMI: two 64-byte stores at `written` and `written + 9` -/
def wide8Vbmi : Step := ⟨8, 72, token9Vbmi512SecondStore + 64⟩
/-- wide superlane, AVX2: 32-byte stores at 0 and 27, a 16-byte store at 55, single bytes at 54, 63 and 71 -/
def wide8Avx2 : Step := ⟨8, 72, 72⟩
/-- wide superlane, `EmitWide8`: a code byte and an 8-byte store per token -/
def wide8Scalar : Step := ⟨8, 72, 72⟩
/-- the scalar writer: a header byte and an unconditional 8-byte store, advancing by the token length -/
def scalar64 (len : Nat) : Step := ⟨1, len, 9⟩

def Int64Step (s : Step) : Prop :=
  s = fix8 ∨ s = wide8Vbmi ∨ s = wide8Avx2 ∨ s = wide8Scalar ∨ ∃ len, len ≤ 9 ∧ s = scalar64 len

theorem int64_step_ok (s : Step) (h : Int64Step s) : s.ok maxInt64Length token9Vbmi512 := by
  rcases h with rfl | rfl | rfl | rfl | ⟨len, hlen, rfl⟩ <;>
    simp [Step.ok, fix8, wide8Vbmi, wide8Avx2, wide8Scalar, scalar64, maxInt64Length, token9Vbmi512,
      token9Vbmi512SecondStore] <;> omega

theorem int64_in_bounds (region : Nat) (steps : List Step) (h : ∀ s ∈ steps, Int64Step s)
    (hr : consumed steps ≤ region) : inBounds (maxInt64Length * region + token9Vbmi512) 0 steps :=
  region_in_bounds _ _ region steps (fun s hs => int64_step_ok s (h s hs)) hr

/-- without the slack byte, a VBMI wide weave on the last 8 elements of a region stores past it -/
theorem int64_slack_needed : ¬inBounds (maxInt64Length * 8 + (token9Vbmi512 - 1)) 0 [wide8Vbmi] := by
  simp [inBounds, wide8Vbmi, maxInt64Length, token9Vbmi512, token9Vbmi512SecondStore]

/-! ## int32 (Int32ElementCodec): 5 bytes per element, slack 2 -/

/-- `MessagePackPrimitives.MaxInt32Length` -/
def maxInt32Length : Nat := 5
/-- `WeaveSlack.Token5Avx2LastStore` -/
def token5Avx2LastStore : Nat := 50
/-- `WeaveSlack.Token5Avx2` -/
def token5Avx2 : Nat := 2

/-- fixint superlane: one 16-byte store -/
def fix16 : Step := ⟨16, 16, 16⟩
/-- wide superlane, VBMI: two 64-byte stores at `written` and `written + 16` -/
def wide16Vbmi : Step := ⟨16, 80, 16 + 64⟩
/-- wide superlane, AVX2: three 32-byte stores at 0, 30 and 50 -/
def wide16Avx2 : Step := ⟨16, 80, token5Avx2LastStore + 32⟩
/-- wide superlane, SSSE3: five 16-byte stores at 15t, a code byte at 75 and a 4-byte store at 76 -/
def wide16Ssse3 : Step := ⟨16, 80, 80⟩
/-- wide superlane, `EmitWide16`: a code byte and a 4-byte store per token -/
def wide16Scalar : Step := ⟨16, 80, 80⟩
/-- mid superlane, 8 elements (`EmitMid8`): 16-byte stores at 0 and 12, 4 bytes past the 24-byte run -/
def mid8 : Step := ⟨8, 24, 12 + 16⟩
/-- mid superlane, 16 elements: a second `EmitMid8` at `written + 24` -/
def mid16 : Step := ⟨16, 48, 24 + 12 + 16⟩
/-- the scalar writer: a header byte and an unconditional 4-byte store, advancing by the token length -/
def scalar32 (len : Nat) : Step := ⟨1, len, 5⟩

def Int32Step (s : Step) : Prop :=
  s = fix16 ∨ s = wide16Vbmi ∨ s = wide16Avx2 ∨ s = wide16Ssse3 ∨ s = wide16Scalar ∨ s = mid8 ∨ s = mid16 ∨
    ∃ len, len ≤ 5 ∧ s = scalar32 len

theorem int32_step_ok (s : Step) (h : Int32Step s) : s.ok maxInt32Length token5Avx2 := by
  rcases h with rfl | rfl | rfl | rfl | rfl | rfl | rfl | ⟨len, hlen, rfl⟩ <;>
    simp [Step.ok, fix16, wide16Vbmi, wide16Avx2, wide16Ssse3, wide16Scalar, mid8, mid16, scalar32,
      maxInt32Length, token5Avx2, token5Avx2LastStore] <;> omega

theorem int32_in_bounds (region : Nat) (steps : List Step) (h : ∀ s ∈ steps, Int32Step s)
    (hr : consumed steps ≤ region) : inBounds (maxInt32Length * region + token5Avx2) 0 steps :=
  region_in_bounds _ _ region steps (fun s hs => int32_step_ok s (h s hs)) hr

/-- with one byte of slack instead of two, an AVX2 wide weave on the last 16 elements stores past the region -/
theorem int32_slack_needed : ¬inBounds (maxInt32Length * 16 + (token5Avx2 - 1)) 0 [wide16Avx2] := by
  simp [inBounds, wide16Avx2, maxInt32Length, token5Avx2, token5Avx2LastStore]

/-- the mid lane needs no slack of its own: its 4 bytes of overhang fit the 5 bytes per element reserved for the
3-byte tokens it writes -/
theorem mid_needs_no_slack : mid8.ok maxInt32Length 0 ∧ mid16.ok maxInt32Length 0 := by
  simp [Step.ok, mid8, mid16, maxInt32Length]

/-! ## Axiom audit -/

#print axioms region_in_bounds
#print axioms int64_in_bounds
#print axioms int32_in_bounds

end MessagePack.Slack
