module Build.Maintenance

open System
open System.Diagnostics
open System.Globalization
open System.IO
open System.Text.Json
open System.Text.RegularExpressions

let root = Directory.GetCurrentDirectory ()

let runIn (directory: string) (file: string) (arguments: string) =
    let info =
        ProcessStartInfo (file, arguments, WorkingDirectory = directory, UseShellExecute = false)

    use started = Process.Start info
    started.WaitForExit ()

    if started.ExitCode <> 0 then
        Console.Error.WriteLine (
            "'"
            + file
            + " "
            + arguments
            + "' exited with code "
            + (string started.ExitCode)
        )

        raise (
            InvalidOperationException (
                "Subprocess failed with exit code "
                + string started.ExitCode
            )
        )

let run (file: string) (arguments: string) =
    runIn root file arguments

/// What a command run from the root prints, and its exit code.
let capture (file: string) (arguments: string) : struct (string * int) =
    let info =
        ProcessStartInfo (file, arguments, WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true)

    use started = Process.Start info
    let output = started.StandardOutput.ReadToEnd ()
    started.WaitForExit ()
    struct (output, started.ExitCode)

let build () =
    run "dotnet" "build Ranvier.Plume.slnx -c Release --nologo"

/// The target frameworks a project file names.
let frameworksOf (project: string) : string[] =
    let text = File.ReadAllText project

    let between (opening: string) (closing: string) =
        match text.IndexOf opening with
        | -1 -> None
        | at -> Some (text.Substring (at + opening.Length, text.IndexOf (closing, at) - at - opening.Length))

    match between "<TargetFrameworks>" "</TargetFrameworks>" with
    | Some list ->
        list.Split (
            ';',
            StringSplitOptions.RemoveEmptyEntries
            ||| StringSplitOptions.TrimEntries
        )
    | None ->
        match between "<TargetFramework>" "</TargetFramework>" with
        | Some one -> [| one.Trim () |]
        | None -> failwith (project + " names no target framework")

let test () =
    for project in Directory.GetFiles (Path.Combine (root, "tests"), "*.fsproj", SearchOption.AllDirectories) do
        for framework in frameworksOf project do
            Console.WriteLine (
                (Path.GetFileNameWithoutExtension project)
                + " on "
                + framework
            )

            run "dotnet" (String.Concat ("run -c Release --no-build --framework ", framework, " --project \"", project, "\" -- --summary"))

/// Copies a tree without its build outputs and its repository data.
let rec copyTree (source: string) (target: string) =
    Directory.CreateDirectory target |> ignore

    for file in Directory.GetFiles source do
        if Path.GetFileName file <> ".git" then
            File.Copy (file, Path.Combine (target, Path.GetFileName file))

    for directory in Directory.GetDirectories source do
        match Path.GetFileName directory with
        | "bin"
        | "obj"
        | "artifacts"
        | ".artifacts"
        | ".git"
        | ".idea"
        | "bench" -> ()
        | name -> copyTree directory (Path.Combine (target, name))

let traced () =
    let work =
        Path.Combine (
            Path.GetTempPath (),
            "ranvier-plume-traced-"
            + Guid.NewGuid().ToString "N"
        )

    copyTree root work

    try
        let tests =
            Path.Combine (work, "tests", "Ranvier.Plume.Tests", "Ranvier.Plume.Tests.fsproj")

        runIn work "dotnet" "build Ranvier.Plume.slnx -c Debug -p:RanvierTrace=true --nologo"
        runIn work "dotnet" "build Ranvier.Plume.slnx -c Release -p:RanvierTrace=true --nologo"

        for framework in frameworksOf tests do
            Console.WriteLine ("Ranvier.Plume.Tests on " + framework + ", traced")

            runIn
                work
                "dotnet"
                (String.Concat ("run -c Release --no-build -p:RanvierTrace=true --framework ", framework, " --project \"", tests, "\" -- --summary"))
    finally
        Directory.Delete (work, true)

// rfs reads the Debug configuration: the outputs of the projects a project references, and the Debug restore.
let check () =
    run "dotnet" "build Ranvier.Plume.slnx -c Debug --nologo"
    run "rfs" "status --reload"
    run "rfs" "check --fail-on-error"

/// The acceptance criteria of the dossier, section 7, as verdicts a reader can run for themselves.
let acceptance () =
    build ()
    let mutable failed = 0

    let verdict (holds: bool) (what: string) =
        if not holds then
            failed <- failed + 1

        Console.WriteLine (
            "  "
            + (if holds then "pass" else "FAIL")
            + "  "
            + what
        )

    let number (text: string) =
        Double.Parse (text, CultureInfo.InvariantCulture)

    let docs = Path.Combine (root, "docs")

    // 7.1: a row passes when the mean of the sample's run totals is inside the range of the baseline's runs, or
    // below it. The runs are the recorded ones: a new run needs the baseline app, which is outside this repository.
    let row =
        Regex @"^  (lines x\d+|7 px|typing)\s+(on|off)\s+(on|off)\s+(on|off)\s+.*?([\d.]+)\s*$"

    let totals (name: string) : (string * float) list =
        [
            for line in File.ReadAllLines (Path.Combine (docs, "bench", name)) do
                let found = row.Match line

                if found.Success then
                    let key = String.Join (", ", [ for group in 1..4 -> found.Groups[group].Value ])
                    yield key, number found.Groups[5].Value
        ]

    let baseline = [ for run in 1..5 -> totals ("baseline-" + (string run) + ".txt") ]
    let sample = [ for run in 1..5 -> totals ("plume-" + (string run) + ".txt") ]
    Console.WriteLine ("7.1 Frame cost, from the ten recorded runs in docs/bench (workload, recycling, cache, layer):")
    let keys = baseline.Head |> List.map fst
    // Every run has the nine rows of the first, each once: a row is then found by its settings, not its place.
    let whole =
        baseline @ sample
        |> List.forall (fun run ->
            List.sort (List.map fst run) = List.sort keys
            && (List.distinct keys).Length = keys.Length)

    verdict
        (whole && keys.Length = 9)
        ("each of the ten runs has the same "
         + (string keys.Length)
         + " rows")

    if whole then
        for key in keys do
            let theirs =
                baseline
                |> List.map (fun run ->
                    run
                    |> List.find (fun (name, _) -> name = key)
                    |> snd)

            let ours =
                sample
                |> List.map (fun run ->
                    run
                    |> List.find (fun (name, _) -> name = key)
                    |> snd)

            let mean = List.average ours

            verdict
                (mean <= List.max theirs)
                (key
                 + ": the sample's mean total "
                 + (mean).ToString("F3", CultureInfo.InvariantCulture)
                 + " ms; the baseline's runs "
                 + ((List.min theirs)).ToString("F3", CultureInfo.InvariantCulture)
                 + " to "
                 + ((List.max theirs)).ToString("F3", CultureInfo.InvariantCulture)
                 + " ms")

    // 7.2: under 512 bytes an insertion once the document is saved.
    let struct (memory, memoryExit) =
        capture "dotnet" "run -c Release --no-build --project samples/EditorShowcase -- --memory"

    let held = Regex.Match (memory, @"after MarkSaved.*?([\d.]+) bytes per insertion")
    Console.WriteLine ("7.2 History memory, from a run made now:")

    verdict
        (memoryExit = 0
         && held.Success
         && number held.Groups[1].Value < 512.0)
        ((if held.Success then held.Groups[1].Value else "?")
         + " bytes an insertion after MarkSaved; the bound is 512")

    // 7.3: the vectorised scan stays only while it is the faster one.
    let struct (load, loadExit) =
        capture "dotnet" "run -c Release --no-build --project samples/EditorShowcase -- --load"

    let scalar = Regex.Match (load, @"scalar scan\s+median ([\d.]+) ms")
    let vectorised = Regex.Match (load, @"vectorised scan\s+median ([\d.]+) ms")
    Console.WriteLine ("7.3 Loading, from a run made now:")

    verdict
        (loadExit = 0
         && scalar.Success
         && vectorised.Success
         && number vectorised.Groups[1].Value < number scalar.Groups[1].Value)
        ("the vectorised scan's median "
         + (if vectorised.Success then
                vectorised.Groups[1].Value
            else
                "?")
         + " ms against the scalar scan's "
         + (if scalar.Success then scalar.Groups[1].Value else "?")
         + " ms")

    // The plan's boxes, and the commits the acceptance record's table names.
    let plan =
        File.ReadAllText (Path.Combine (docs, "superpowers", "plans", "2026-11-18-plume-phase-1.md"))

    let ticked = Regex.Matches(plan, @"(?m)^- \[x\] \*\*Step").Count
    let unticked = Regex.Matches(plan, @"(?m)^- \[ \] ").Count

    let late =
        Regex.Matches(plan, @"(?m)^- \[x\] \*\*Step \d+ \((?:made|completed) late\)").Count

    Console.WriteLine ("The plan and the record:")

    verdict
        (unticked = 0 && ticked = 41)
        ((string ticked)
         + " steps ticked and "
         + (string unticked)
         + " not, of the plan's 41; "
         + (string late)
         + " of the ticked are marked as made or completed late")

    let record = File.ReadAllText (Path.Combine (docs, "ACCEPTANCE.md"))
    let from = record.IndexOf "## The plan, task by task"
    // The table ends where the next section starts.
    let until = if from < 0 then -1 else record.IndexOf ("\n## ", from + 1)

    let commits =
        if from < 0 || until < from then
            []
        else
            [
                for found in Regex.Matches (record.Substring (from, until - from), @"`([0-9a-f]{7})`") -> found.Groups[1].Value
            ]
            |> List.distinct

    let missing =
        commits
        |> List.filter (fun commit ->
            let struct (_, code) =
                capture "git" (String.Concat ("cat-file -e ", commit, "^{commit}")) in

            code <> 0)

    verdict
        (not commits.IsEmpty && missing.IsEmpty)
        ((string commits.Length)
         + " commits named by the record's table, "
         + (string missing.Length)
         + " of them not in the repository")

    if failed > 0 then
        Console.Error.WriteLine ((string failed) + " acceptance checks failed")
        failwith "Verification failed"

    Console.WriteLine ("every acceptance check passed")

/// What a command run in a folder prints, and its exit code.
let captureIn (directory: string) (file: string) (arguments: string) : struct (string * int) =
    let info =
        ProcessStartInfo (file, arguments, WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true)

    use started = Process.Start info
    let output = started.StandardOutput.ReadToEnd ()
    started.WaitForExit ()
    struct (output, started.ExitCode)

// Steps 1.3 and 2.2 of the plan ask for a run of the tests before their implementation exists. The work was not
// done in that order (docs/ACCEPTANCE.md, "The order the work was done in"), so the run is made here: a task's
// commit builds as it is, and its tests stop compiling once the task's implementation file is taken out.
let red () =
    let cases =
        [
            "1.3", "20c43cd", "Text.fs", "TextTests.fs"
            "2.2", "673af03", "ChangeSet.fs", "ChangeSetTests.fs"
        ]

    let mutable failed = 0

    for step, commit, implementation, tests in cases do
        let work =
            Path.Combine (Path.GetTempPath (), "ranvier-plume-red-" + Guid.NewGuid().ToString "N")

        Directory.CreateDirectory work |> ignore

        try
            let archive = Path.Combine (work, "tree.zip")
            run "git" (String.Concat ("archive --format=zip -o \"", archive, "\" ", commit))
            let tree = Path.Combine (work, "tree")
            Compression.ZipFile.ExtractToDirectory (archive, tree)
            let project = "tests/Ranvier.Plume.Tests/Ranvier.Plume.Tests.fsproj"
            let build = String.Concat ("build ", project, " -c Release --nologo -v q")
            let struct (_, asIs) = captureIn tree "dotnet" build
            let library = Path.Combine (tree, "src", "Ranvier.Plume", "Ranvier.Plume.fsproj")
            let entry = String.Concat ("<Compile Include=\"", implementation, "\" />")
            let listed = File.ReadAllText library
            File.WriteAllText (library, listed.Replace (entry, ""))
            File.Delete (Path.Combine (tree, "src", "Ranvier.Plume", implementation))
            let struct (output, without) = captureIn tree "dotnet" build

            // An error line is "<file>(<line>,<column>): error FS<number>: <text> [<project>]".
            let errors =
                [
                    for found in Regex.Matches (output, @"(?m)^.*[\\/]([\w.]+\.fs)\((\d+),(\d+)\): error (FS\d+): (.*?)(?: \[.*\])?\r?$") ->
                        found.Groups[1].Value,
                        found.Groups[4].Value,
                        String.Concat (
                            found.Groups[1].Value,
                            "(",
                            found.Groups[2].Value,
                            ",",
                            found.Groups[3].Value,
                            "): error ",
                            found.Groups[4].Value,
                            ": ",
                            found.Groups[5].Value
                        )
                ]
                |> List.distinct

            // FS0039 is "a name is not defined": the type itself, or a function of its module.
            let named =
                errors
                |> List.filter (fun (file, code, _) -> file = tests && code = "FS0039")

            let elsewhere =
                errors
                |> List.filter (fun (file, _, _) ->
                    not (file.EndsWith "Tests.fs")
                    && file <> "Helpers.fs")

            let holds =
                listed.Contains entry
                && asIs = 0
                && without <> 0
                && not named.IsEmpty
                && elsewhere.IsEmpty

            if not holds then
                failed <- failed + 1

            Console.WriteLine (
                "  "
                + (if holds then "pass" else "FAIL")
                + "  step "
                + step
                + ", at "
                + commit
                + ": the commit builds as it is (exit code "
                + (string asIs)
                + "); without "
                + implementation
                + " the test project does not compile (exit code "
                + (string without)
                + ")"
            )

            Console.WriteLine (
                "        "
                + (string errors.Length)
                + " distinct errors, all in the test project's files: "
                + (if elsewhere.IsEmpty then "true" else "false")
                + "; "
                + (string named.Length)
                + " of them in "
                + tests
                + " are FS0039, a name that is not defined"
            )

            match named with
            | (_, _, first) :: _ -> Console.WriteLine ("        the first: " + first)
            | [] -> ()
        finally
            Directory.Delete (work, true)

    if failed > 0 then
        Console.Error.WriteLine (
            (string failed)
            + " of "
            + (string cases.Length)
            + " fails-first runs did not fail as the plan says"
        )

        failwith "Verification failed"

    Console.WriteLine ("both runs fail for the reason the plan gives: what the tests are written against is not there")

// The characters two columns wide are the classes W and F of Unicode's East Asian Width property. The data file
// lists a class for each assigned code point; its header gives the default of the code points it does not list,
// and the five ranges below are that header's, as of version 18.0.0.
let widths (path: string) =
    let listed = ResizeArray<struct (int * int)>()
    let mutable version = "a file without a version line"

    for raw in File.ReadLines path do
        if raw.StartsWith "# EastAsianWidth-" then
            version <- raw.Substring(2).Trim()

        let line = (raw.Split '#').[0].Trim()

        if line.Length > 0 then
            let parts = line.Split ';'
            let kind = parts[1].Trim()

            if kind = "W" || kind = "F" then
                let points = parts[0].Trim().Split("..", StringSplitOptions.None)
                let first = Convert.ToInt32 (points[0], 16)

                listed.Add (
                    struct (first,
                            (if points.Length > 1 then
                                 Convert.ToInt32 (points[1], 16)
                             else
                                 first))
                )

    listed.AddRange
        [
            struct (0x3400, 0x4DBF)
            struct (0x4E00, 0x9FFF)
            struct (0xF900, 0xFAFF)
            struct (0x20000, 0x2FFFD)
            struct (0x30000, 0x3FFFD)
        ]

    // Ranges that touch or overlap are one range.
    let merged =
        (List.empty,
         listed
         |> Seq.sortBy (fun (struct (first, _)) -> first))
        ||> Seq.fold (fun done' (struct (first, last)) ->
            match done' with
            | struct (start, finish) :: rest when first <= finish + 1 -> struct (start, max finish last) :: rest
            | _ -> struct (first, last) :: done')
        |> List.rev

    let source =
        File.ReadAllText (Path.Combine (root, "src", "Ranvier.Plume", "Columns.fs"))

    let table =
        [
            for found in Regex.Matches (source, @"struct \(0x([0-9A-F]+), 0x([0-9A-F]+)\)") ->
                struct (Convert.ToInt32 (found.Groups[1].Value, 16), Convert.ToInt32 (found.Groups[2].Value, 16))
        ]

    if table = merged then
        Console.WriteLine (
            "the table of Columns.fs has the "
            + (string merged.Length)
            + " ranges of "
            + version
        )
    else
        Console.Error.WriteLine (
            "the table of Columns.fs has "
            + (string table.Length)
            + " ranges and differs from the "
            + (string merged.Length)
            + " of "
            + version
            + ", which are:"
        )

        for struct (first, last) in merged do
            Console.WriteLine (
                "            struct (0x"
                + (first).ToString("X4", CultureInfo.InvariantCulture)
                + ", 0x"
                + (last).ToString("X4", CultureInfo.InvariantCulture)
                + ")"
            )

        failwith "Verification failed"

// The hot reload host ends with exit code 0 whatever its steps found, so the steps are read from its result.
let dev () =
    let sample = Path.Combine (root, "samples", "EditorShowcase")
    run "dotnet" (String.Concat ("build \"", sample, "\" -c Debug --nologo"))

    let work =
        Path.Combine (Path.GetTempPath (), "ranvier-plume-dev-" + Guid.NewGuid().ToString "N")

    let copy = Path.Combine (work, "EditorShowcase")
    Directory.CreateDirectory copy |> ignore

    try
        for file in Directory.GetFiles sample do
            match Path.GetExtension file with
            | ".fs"
            | ".fsproj" -> File.Copy (file, Path.Combine (copy, Path.GetFileName file))
            | _ -> ()

        let scenario = Path.Combine (work, "hot-reload.json")
        File.Copy (Path.Combine (sample, "hot-reload.json"), scenario)

        run
            "dotnet"
            (String.Concat ("run -c Debug --no-build --project \"", sample, "\" -- dev -hidden -sources \"", copy, "\" -bench \"", scenario, "\""))

        let results = Path.Combine (work, "results")

        if
            not (Directory.Exists results)
            || Directory.GetFiles(results, "*.json").Length = 0
        then
            Console.Error.WriteLine ("the hot reload run wrote no result")
            failwith "Verification failed"

        use document =
            JsonDocument.Parse (File.ReadAllText (Directory.GetFiles(results, "*.json")[0]))

        let mutable failed = 0
        let mutable steps = 0

        for step in document.RootElement.EnumerateArray () do
            let ok = step.GetProperty("ok").GetBoolean()
            steps <- steps + 1

            if not ok then
                failed <- failed + 1

            let detail = step.GetProperty("detail").GetString()

            Console.WriteLine (
                "  "
                + (if ok then "ok  " else "FAIL")
                + "  "
                + (step.GetProperty("step").GetString())
                + "  "
                + (if detail.Length > 90 then
                       detail.Substring (0, 90)
                   else
                       detail)
            )

        if failed > 0 then
            Console.Error.WriteLine (
                (string failed)
                + " of "
                + (string steps)
                + " hot reload steps failed"
            )

            failwith "Verification failed"

        Console.WriteLine (
            (string steps)
            + " of "
            + (string steps)
            + " hot reload steps passed; the window was never shown"
        )
    finally
        Directory.Delete (work, true)
