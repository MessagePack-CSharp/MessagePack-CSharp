/-
The decode side of the element codecs (`ReadElements` in PrimitiveCollectionFormatters.ElementCodecs.cs):
what Slack.lean is to the writers.

A decode step loads a fixed number of bytes from the unread window and stores whole vectors into the
destination, so it can read more bytes than the tokens it consumes and write more elements than it decodes
(the "garbage lane": the AVX2 int32 gather stores 7 elements and consumes 6). Three guards keep that inside
the buffers: the loop runs a step only while `guard` elements remain, the step is tried only on a window of
`need` bytes, and the scalar reader takes over otherwise.

  load_in_window      a step tried on a window of `need` bytes loads and advances inside the window
  store_in_dest       a step run while `guard` elements remain stores inside the destination and leaves the
                      element index inside it
  *_safe              every step of every codec satisfies the conditions of the two theorems
  garbage_lane_needs_guard   why the loop guard is the block and not the consumed count: the same step under
                      a guard of what it consumes stores past the destination

The steps are (guard, need, load, advance, consume, store), read off the loops; that reading is the premise.
tests/MessagePack.Tests/DecodeBoundsTests.cs runs the compiled loops against a guard page and a canary, on
the tier the machine has. Standard axioms only.
-/

namespace MessagePack.DecodeBounds

structure Step where
  /-- elements that must remain for the step to run (the loop's guard, or the tier's own `count - i >= n`) -/
  guard : Nat
  /-- window bytes the step is tried on (`window.Length >= need`) -/
  need : Nat
  /-- bytes of the window its loads reach -/
  load : Nat
  /-- bytes the buffer advances by when the gate passes -/
  advance : Nat
  /-- elements consumed when the gate passes -/
  consume : Nat
  /-- destination elements its stores reach from the current element, whether or not the gate passes -/
  store : Nat
deriving DecidableEq

def Step.safe (s : Step) : Prop :=
  s.load ≤ s.need ∧ s.advance ≤ s.need ∧ s.store ≤ s.guard ∧ s.consume ≤ s.guard ∧ 0 < s.consume

instance (s : Step) : Decidable s.safe := by unfold Step.safe; infer_instance

/-- no load reaches past the window, and the advance stays inside it -/
theorem load_in_window (s : Step) (hs : s.safe) (window : Nat) (hw : s.need ≤ window) :
    s.load ≤ window ∧ s.advance ≤ window := by
  unfold Step.safe at hs
  omega

/-- no store reaches past the destination, and the index stays inside it -/
theorem store_in_dest (s : Step) (hs : s.safe) (i count : Nat) (hg : i + s.guard ≤ count) :
    i + s.store ≤ count ∧ i + s.consume ≤ count := by
  unfold Step.safe at hs
  omega

/-! ## The steps, codec by codec -/

/-- sbyte / byte / bool: verbatim runs of 64, 32 or 16 one-byte tokens -/
def byteSteps : List Step := [⟨64, 64, 64, 64, 64, 64⟩, ⟨32, 32, 32, 32, 32, 32⟩, ⟨16, 16, 16, 16, 16, 16⟩]

/-- int16 / uint16 (loop guard 16): fixint run; 16 three-byte tokens from a 64-byte load (VBMI); 10 tokens from a
32-byte load, stored as two 16-byte halves 10 bytes apart = 13 elements (AVX2); 5 tokens from a 16-byte load,
stored as 8 elements (SSSE3); the constant-stride loop over 48 bytes -/
def int16Steps : List Step :=
  [⟨16, 16, 16, 16, 16, 16⟩, ⟨16, 64, 64, 48, 16, 16⟩, ⟨16, 32, 32, 30, 10, 13⟩, ⟨16, 16, 16, 15, 5, 8⟩,
   ⟨16, 48, 48, 48, 16, 16⟩]

/-- int32 (loop guard 16): fixint run; 16 five-byte tokens from 64-byte loads at 0 and 16 (VBMI); the mid lane, a
16-byte load at 12 and one 8-element store, inside the 80-byte tier and inside the 32-byte tier; 6 tokens from
a 32-byte load, stored as two 16-byte halves 12 bytes apart = 7 elements (AVX2); 3 tokens from a 16-byte load,
stored as 4 elements (SSSE3); the constant-stride loop over 80 bytes -/
def int32Steps : List Step :=
  [⟨16, 16, 16, 16, 16, 16⟩, ⟨16, 80, 80, 80, 16, 16⟩, ⟨16, 80, 28, 24, 8, 8⟩, ⟨16, 32, 32, 24, 8, 8⟩,
   ⟨16, 32, 32, 30, 6, 7⟩, ⟨16, 16, 16, 15, 3, 4⟩, ⟨16, 80, 80, 80, 16, 16⟩]

/-- uint32: the int32 steps without the mid lane -/
def uint32Steps : List Step :=
  [⟨16, 16, 16, 16, 16, 16⟩, ⟨16, 80, 80, 80, 16, 16⟩, ⟨16, 32, 32, 30, 6, 7⟩, ⟨16, 16, 16, 15, 3, 4⟩,
   ⟨16, 80, 80, 80, 16, 16⟩]

/-- int64 / uint64 (loop guard 8): fixint run, probed with a 16-byte load; 7 nine-byte tokens from a 64-byte load,
stored as 8 elements (VBMI); 3 tokens from a 32-byte load, stored as 4 elements (AVX2); the constant-stride loop
over 72 bytes -/
def int64Steps : List Step :=
  [⟨8, 16, 16, 8, 8, 8⟩, ⟨8, 64, 64, 63, 7, 8⟩, ⟨8, 32, 32, 27, 3, 4⟩, ⟨8, 72, 72, 72, 8, 8⟩]

/-- float32: each tier has a loop of its own, so the guards differ (16, 8, 4, 16) -/
def singleSteps : List Step :=
  [⟨16, 80, 80, 80, 16, 16⟩, ⟨8, 32, 32, 30, 6, 7⟩, ⟨4, 16, 16, 15, 3, 4⟩, ⟨16, 80, 80, 80, 16, 16⟩]

/-- float64: guards 8, 4, 2, 16; the 128-bit tier decodes one token from a 16-byte load and stores 2 elements -/
def doubleSteps : List Step :=
  [⟨8, 64, 64, 63, 7, 8⟩, ⟨4, 32, 32, 27, 3, 4⟩, ⟨2, 16, 16, 9, 1, 2⟩, ⟨16, 144, 144, 144, 16, 16⟩]

theorem byte_safe : ∀ s ∈ byteSteps, s.safe := by decide
theorem int16_safe : ∀ s ∈ int16Steps, s.safe := by decide
theorem int32_safe : ∀ s ∈ int32Steps, s.safe := by decide
theorem uint32_safe : ∀ s ∈ uint32Steps, s.safe := by decide
theorem int64_safe : ∀ s ∈ int64Steps, s.safe := by decide
theorem single_safe : ∀ s ∈ singleSteps, s.safe := by decide
theorem double_safe : ∀ s ∈ doubleSteps, s.safe := by decide

/-- The AVX2 int32 gather under a guard of the 6 elements it consumes would store its 7th, garbage, element
past the destination. The loop's guard of 16 is what makes the garbage lane harmless. -/
theorem garbage_lane_needs_guard : ¬(⟨6, 32, 32, 30, 6, 7⟩ : Step).safe := by decide

/-! ## Axiom audit -/

#print axioms store_in_dest
#print axioms int32_safe
#print axioms double_safe

end MessagePack.DecodeBounds
