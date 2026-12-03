module Build.Measurements

open System
open System.Globalization
open System.IO
open System.Text.Json
open System.Text.RegularExpressions
open Ranvier.Build

let proofTools = "proofs/Tools/ProofTools.fsproj"

let benchmark name =
    command name {
        stage "run benchmark" {
            let! libraries = Opt.stringOption "--lib-dir"

            let properties =
                libraries
                |> Option.map (fun d -> "-p:BenchmarkLibraryDir=" + Path.GetFullPath d)
                |> Option.toList

            cmd $"dotnet run --project {proofTools} -c Release {properties} -- {name}"
        }
    }

let proofs =
    stage "compile and audit Rocq proofs" {
        proc {
            let! ctx = Proc.context
            let root = ctx.WorkDir

            let dotnet =
                match ctx.Env.TryGetValue "DOTNET" with
                | true, value when not (String.IsNullOrWhiteSpace value) -> value
                | _ -> "dotnet"

            let work =
                Path.Combine (root, "artifacts", "plume-proofs." + Guid.NewGuid().ToString("N"))

            Directory.CreateDirectory work |> ignore

            let theories =
                [
                    "Retention"
                    "Edits"
                    "Cursors"
                    "Snapshots"
                    "InputGeometry"
                    "Search"
                    "Folds"
                    "Brackets"
                ]

            let observations = Path.Combine (work, "Observations.v")

            try
                do!
                    cmd $"{dotnet} build tests/Ranvier.Plume.Tests/Ranvier.Plume.Tests.fsproj -c Release --nologo"
                    |> Proc.run

                do!
                    cmd $"{dotnet} run --project {proofTools} -c Release -- observations {observations}"
                    |> Proc.run

                for theory in theories @ [ "Audit" ] do
                    let file = theory + ".v"
                    File.Copy (Path.Combine (root, "proofs", file), Path.Combine (work, file))

                for file in Directory.GetFiles (work, "*.v") do
                    if Regex.IsMatch (File.ReadAllText file, @"(?m)(^|\s)(Admitted|admit|give_up|Axiom|Conjecture)([\s.]|$)") then
                        failwith ("Unproved declaration in " + file)

                for theory in theories @ [ "Observations" ] do
                    do!
                        cmd $"rocq compile -Q . Plume {theory}.v"
                        |> Cmd.workdir work
                        |> Proc.run

                let! audit =
                    cmd $"rocq compile -Q . Plume Audit.v"
                    |> Cmd.workdir work
                    |> Proc.lines

                let count prefix (lines: seq<string>) =
                    lines
                    |> Seq.filter (fun line -> line.StartsWith ((prefix: string), StringComparison.Ordinal))
                    |> Seq.length

                let expected =
                    File.ReadLines (Path.Combine (work, "Audit.v"))
                    |> count "Print Assumptions "

                let closed = count "Closed under the global context" audit

                if expected <> closed then
                    failwith (String.concat Environment.NewLine audit)

                do!
                    cmd $"rocq check -silent -Q . Plume Plume.Audit Plume.Observations"
                    |> Cmd.workdir work
                    |> Proc.run

                let examples = File.ReadLines observations |> count "Example "

                ctx.WriteLine (
                    string closed
                    + " closed proof obligations; "
                    + string examples
                    + " F# observations checked."
                )
            finally
                Directory.Delete (work, true)
        }
    }

let compare (writeJson: (string -> unit) option) =
    stage "compare editor profiles" {
        let! baseline = Opt.string "--baseline"
        and! candidate = Opt.stringOption "--candidate"
        and! blocks = Opt.int "--blocks" |> Opt.def 6
        and! frames = Opt.int "--frames" |> Opt.def 160

        proc {
            if
                blocks < 2
                || blocks > 100
                || frames < 1
                || frames > 10000
            then
                invalidArg "range" "Expected 2..100 blocks and 1..10000 frames."

            let! ctx = Proc.context

            let builds =
                [
                    yield "baseline", Path.GetFullPath (baseline, ctx.WorkDir)
                    for value in Option.toList candidate -> "candidate", Path.GetFullPath (value, ctx.WorkDir)
                ]

            use output = new MemoryStream ()
            use writer = new Utf8JsonWriter (output, JsonWriterOptions (Indented = true))
            writer.WriteStartObject ()
            writer.WriteNumber ("framesPerRound", frames)
            writer.WriteNumber ("blocks", blocks)
            writer.WriteStartArray ("samples")

            for block in 1..blocks do
                let order = if block % 2 = 0 then List.rev builds else builds

                for workload in [ "typing"; "lines x3" ] do
                    for name, program in order do
                        let! lines =
                            cmd $"dotnet {program} --profile --frames {string frames}"
                            |> Cmd.env "DOTNET_TieredCompilation" "0"
                            |> Cmd.env "PLUME_PROFILE_INPUT" "1"
                            |> Cmd.env "PLUME_PROFILE" (workload + "|every feature")
                            |> Proc.lines

                        let pattern =
                            @"^\s*"
                            + Regex.Escape (workload)
                            + @"\s+every feature\s+([\d.]+)\s+([\d.]+)\s+([\d.]+)\s+([\d.]+)\s+"

                        let rows =
                            lines
                            |> Seq.map (fun line -> Regex.Match (line, pattern))
                            |> Seq.filter _.Success
                            |> Seq.toArray

                        if rows.Length <> 1 then
                            failwith (
                                "Expected one summary for "
                                + name
                                + ", "
                                + workload
                            )

                        writer.WriteStartObject ()
                        writer.WriteNumber ("block", block)
                        writer.WriteString ("build", name)
                        writer.WriteString ("workload", workload)

                        for index, field in List.indexed [ "dispatchMs"; "callbackMs"; "windowStepMs"; "wholeTurnMs" ] do
                            writer.WriteNumber (field, Double.Parse (rows[0].Groups[index + 1].Value, CultureInfo.InvariantCulture))

                        writer.WriteEndObject ()

            writer.WriteEndArray ()
            writer.WriteEndObject ()
            writer.Flush ()
            let json = Text.Encoding.UTF8.GetString (output.ToArray ())

            match writeJson with
            | Some write -> write json
            | None -> ctx.WriteLine json
        }
    }
