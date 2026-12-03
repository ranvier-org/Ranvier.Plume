module Plume.ProofTools

[<EntryPoint>]
let main argv =
    match argv with
    | [| "observations"; path |] -> Conformance.generate path
    | [| "bench-reader" |] -> BenchReader.measure ()
    | [| "bench-retention" |] -> BenchRetention.measure ()
    | [| "bench-text" |] -> BenchText.measure ()
    | [| "bench-search" |] -> MeasureSearch.measure ()
    | _ -> invalidArg "argv" "Expected observations <file> or a benchmark name"
    0
