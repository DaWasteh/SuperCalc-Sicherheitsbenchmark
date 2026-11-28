import SuperCalc

def collectJsonFiles (args : List String) : IO (List System.FilePath) := do
  match args with
  | ["--dir", dir] =>
    let entries ← System.FilePath.readDir ⟨dir⟩
    let files := entries.toList
      |>.map (fun e => e.path)
      |>.filter (fun p => p.extension == some "json")
      |>.mergeSort (fun a b => a.toString ≤ b.toString)
    pure files
  | paths =>
    pure (paths.map System.FilePath.mk)

def main (args : List String) : IO UInt32 := do
  if args.isEmpty then
    IO.println s!"supercalc-verify {SuperCalc.verificationVersion}"
    IO.println "Usage: supercalc-verify --dir <directory> | <case1.json> [case2.json ...]"
    return 0
  let files ← collectJsonFiles args
  if files.isEmpty then
    IO.eprintln "ERROR: No JSON verification cases found."
    return 1
  let mut failures : Nat := 0
  for file in files do
    let content ← IO.FS.readFile file
    match SuperCalc.Cli.verifyEnvelopeJson content with
    | .ok msg =>
      IO.println msg
    | .error err =>
      IO.eprintln s!"FAIL {file}: {err}"
      failures := failures + 1
  if failures == 0 then
    IO.println s!"All {files.length} verification cases passed."
    return 0
  else
    IO.eprintln s!"{failures} of {files.length} verification cases FAILED."
    return 1
