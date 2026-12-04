/-
Prints what the models compute for a fixed set of inputs, for tests/MessagePack.Tests/LeanModelVectorTests.cs
to compare against the C# implementation. The proofs say the models are right for every input; these vectors
are the only thing that ties the models to the code they were transcribed from.

  cd sandbox/Lean && lake build
  lake env lean --run Vectors.lean int64 > vectors/int64.txt
  lake env lean --run Vectors.lean int32 > vectors/int32.txt
  lake env lean --run Vectors.lean timestamp > vectors/timestamp.txt
  lake env lean --run Vectors.lean slack > vectors/slack.txt
  lake env lean --run Vectors.lean headers > vectors/headers.txt

Lines (all numbers hex, fixed width):

  W64  <value> <len> <code> <payload>     writeInt64 / writeUInt64 / writeInt32: only the top len-1 bytes of
  WU64 <value> <len> <code> <payload>     the payload belong to the token
  W32  <value> <len> <code> <payload>
  R64  <code> <next 8 bytes> <value> <len>    readInt64 / readUInt64 / readInt32 on a 9-byte window
  R64  <code> <next 8 bytes> -                TokenMismatch
  RU64 ...
  R32  ...
  WT   <ticks> <token bytes>              Timestamp.write on a UTC DateTime's ticks
  RT   <token bytes> <ticks>              Timestamp.read; the token bytes are the whole buffer
  RT   <token bytes> -                    TokenMismatch
  SLACK64 <max token length> <slack> <offset of the store that overhangs>     decimal: the constants the
  SLACK32 <max token length> <slack> <offset of the store that overhangs>     reservation proof is stated over
  TK   <code> <next 4 bytes> <payload> <children> <size>     Tokens.readToken (TryReadToken on a 6-byte window)
  TK   <code> <next 4 bytes> -                               TokenMismatch
  L32  <u32 length> <count>            Headers.length32: an array32 / map32 header read as an int count
  L32  <u32 length> -                  TokenMismatch
  P32  <u32 length> <token size>       a bin32 / str32 header, then Headers.payloadTokenSize with a 5-byte header
  P32  <u32 length> -                  TokenMismatch (the count or the total is not an int)
-/
import MessagePackProofs.Int64Lanes
import MessagePackProofs.Int32Lanes
import MessagePackProofs.Timestamp
import MessagePackProofs.Slack
import MessagePackProofs.Headers
import MessagePackProofs.Tokens

open MessagePack.Int64Lanes
open MessagePack

/-- 2^k - 1, 2^k, 2^k + 1 and their negations: every format boundary, each side of it -/
def edges (w : Nat) : List (BitVec w) := Id.run do
  let mut r : List (BitVec w) := []
  for k in [0:w + 1] do
    let b : BitVec w := BitVec.ofNat w (2 ^ k)
    r := r ++ [b - 1, b, b + 1, -b - 1, -b, -b + 1]
  return r

/-- a fixed pseudo-random stream (Knuth's MMIX LCG), each word also at every magnitude and sign -/
def randoms (w : Nat) (count : Nat) : List (BitVec w) := Id.run do
  let mut r : List (BitVec w) := []
  let mut x : BitVec 64 := 0x9e3779b97f4a7c15
  for i in [0:count] do
    x := x * 6364136223846793005 + 1442695040888963407
    let y : BitVec w := (x >>> (64 - w)).setWidth w
    r := r ++ [y, y >>> (i % w), y.sshiftRight (i % w)]
  return r

def payloads : List (BitVec 64) :=
  [0, -1, 0x8000000000000000, 0x7fffffffffffffff, 0x0080000000000000, 0x007fffffffffffff,
   0x0000800000000000, 0x00007fffffffffff, 0x0000000080000000, 0x000000007fffffff,
   0x8080808080808080, 0x0123456789abcdef, 0xfedcba9876543210,
   0x7fffffff00000000, 0x8000000000000001, 0xffffffff80000000, 0xffffffff7fffffff, 0x0000000100000000]

/-- every payload for the int formats (0xcc..0xd3), two for the codes whose answer does not depend on it -/
def payloadsFor (c : Nat) : List (BitVec 64) :=
  if 0xcc ≤ c ∧ c ≤ 0xd3 then payloads else [0, -1]

def readLine {w : Nat} (tag : String) (c : BitVec 8) (p : BitVec 64) (r : Option (BitVec w × Nat)) : String :=
  match r with
  | some (v, len) => s!"{tag} {c.toHex} {p.toHex} {v.toHex} {len}"
  | none => s!"{tag} {c.toHex} {p.toHex} -"

def int64 : IO Unit := do
  let values := edges 64 ++ randoms 64 200
  for v in values do
    let t := writeInt64 v
    IO.println s!"W64 {v.toHex} {t.len} {t.code.toHex} {t.payload.toHex}"
  for v in values do
    let t := writeUInt64 v
    IO.println s!"WU64 {v.toHex} {t.len} {t.code.toHex} {t.payload.toHex}"
  for n in [0:256] do
    for p in payloadsFor n do
      let c : BitVec 8 := BitVec.ofNat 8 n
      IO.println (readLine "R64" c p (readInt64 c p))
      IO.println (readLine "RU64" c p (readUInt64 c p))

def int32 : IO Unit := do
  for v in edges 32 ++ randoms 32 200 do
    let t := Int32Lanes.writeInt32 v
    IO.println s!"W32 {v.toHex} {t.len} {t.code.toHex} {t.payload.toHex}"
  for n in [0:256] do
    for p in payloadsFor n do
      let c : BitVec 8 := BitVec.ofNat 8 n
      IO.println (readLine "R32" c p (Int32Lanes.readInt32 c p))

/-- the top `count` bytes of `x`, big-endian, as hex -/
def beBytes {w : Nat} (x : BitVec w) (count : Nat) : String :=
  String.join ((List.range count).map fun i => ((x >>> (w - 8 * (i + 1))).setWidth 8).toHex)

/-- the bytes a `Wire` stands for -/
def wireHex : Timestamp.Wire → String
  | .fix code payload len => code.toHex ++ "ff" ++ beBytes payload (len.toNat - 2)
  | .ext96 n s => "c70cff" ++ beBytes n 4 ++ beBytes s 8

def timestamp : IO Unit := do
  let max : BitVec 64 := Timestamp.maxTicks
  let second : BitVec 64 := 10000000
  let epoch : BitVec 64 := 621355968000000000
  -- the edges of DateTime, of the unix epoch and of the 32-bit and 34-bit seconds fields
  let mut ticks : List (BitVec 64) := [0, 1, 99, 100, second - 1, second, second + 1, max - second, max - 1, max]
  for base in [epoch, epoch + 0xffffffff * second, epoch + 0x100000000 * second,
      epoch + 0x3ffffffff * second, epoch + 0x400000000 * second] do
    ticks := ticks ++ [base - second, base - 1, base, base + 1, base + second - 1, base + second]
  -- a pseudo-random stream over the whole range, over whole seconds and over the timestamp64 range
  let mut x : BitVec 64 := 0x9e3779b97f4a7c15
  for _ in [0:200] do
    x := x * 6364136223846793005 + 1442695040888963407
    let t := x % (max + 1)
    ticks := ticks ++ [t, t / second * second, epoch + x % (0x400000000 * second)]
  for t in ticks do
    IO.println s!"WT {t.toHex} {wireHex (Timestamp.write t)}"
  -- what the writer produced, then fields a writer never produces
  let mut wires : List Timestamp.Wire := ticks.map Timestamp.write
  for n in ([0, 1, 999999999, 1000000000, 0x3fffffff] : List (BitVec 64)) do
    for s in ([0, 1, 0xffffffff, 0x100000000, 0x3ffffffff] : List (BitVec 64)) do
      wires := wires ++ [.fix 0xd7 (n <<< 34 ||| s) 10]
  for s in ([0, 1, 0x7fffffff, 0x80000000, 0xffffffff] : List (BitVec 64)) do
    wires := wires ++ [.fix 0xd6 (s <<< 32) 6]
  for n in ([0, 99, 999999999, 1000000000, 0xffffffff] : List (BitVec 32)) do
    for s in ([Timestamp.minTimestampSeconds - 1, Timestamp.minTimestampSeconds, Timestamp.minTimestampSeconds + 1,
        -1, 0, 0x400000000, Timestamp.maxTimestampSeconds - 1, Timestamp.maxTimestampSeconds,
        Timestamp.maxTimestampSeconds + 1, 0x7fffffffffffffff, 0x8000000000000000,
        0xffffffffffffffff - 62135596800, 0x8000000000000000 - 62135596800] : List (BitVec 64)) do
      wires := wires ++ [.ext96 n s]
  for w in wires do
    match Timestamp.read w with
    | some t => IO.println s!"RT {wireHex w} {t.toHex}"
    | none => IO.println s!"RT {wireHex w} -"

def headers : IO Unit := do
  let fields : List (BitVec 32) :=
    [0, 1, 0x000000ff, 0x00010000, 0x01020304, 0x7fffffff, 0x80000000, 0xff000000, 0xffff0000, 0xffffffff]
  for n in [0:256] do
    -- only the multi-byte headers (bin, ext, str8+, array16+, map16+) read the length field
    for f in (if (0xc4 ≤ n ∧ n ≤ 0xc9) ∨ 0xd9 ≤ n then fields else [0xffffffff]) do
      let c : BitVec 8 := BitVec.ofNat 8 n
      let t := Tokens.readToken c f
      if t.ok then
        IO.println s!"TK {c.toHex} {f.toHex} {t.payload.toHex} {t.children.toHex} {t.size.toNat}"
      else
        IO.println s!"TK {c.toHex} {f.toHex} -"
  let lengths : List (BitVec 32) :=
    [0, 1, 255, 65536, 0x7ffffff9, 0x7ffffffa, 0x7ffffffb, 0x7ffffffc, 0x7ffffffe, 0x7fffffff, 0x80000000,
     0x80000001, 0xfffffffa, 0xfffffffb, 0xffffffff]
  for n in lengths do
    match Headers.length32 n with
    | some count => IO.println s!"L32 {n.toHex} {count.toNat}"
    | none => IO.println s!"L32 {n.toHex} -"
  for n in lengths do
    match (Headers.length32 n).bind (Headers.payloadTokenSize 5) with
    | some size => IO.println s!"P32 {n.toHex} {size.toNat}"
    | none => IO.println s!"P32 {n.toHex} -"

def main (args : List String) : IO Unit :=
  match args with
  | ["int64"] => int64
  | ["int32"] => int32
  | ["timestamp"] => timestamp
  | ["slack"] => do
    IO.println s!"SLACK64 {Slack.maxInt64Length} {Slack.token9Vbmi512} {Slack.token9Vbmi512SecondStore}"
    IO.println s!"SLACK32 {Slack.maxInt32Length} {Slack.token5Avx2} {Slack.token5Avx2LastStore}"
  | ["headers"] => headers
  | _ => throw (IO.userError "usage: lake env lean --run Vectors.lean (int64|int32|timestamp|slack|headers)")
