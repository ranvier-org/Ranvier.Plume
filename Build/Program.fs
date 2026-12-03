module Build.Program

open System
open System.IO
open System.IO.Compression
open System.Xml.Linq
open Ranvier.Build
open Ranvier.Build.Recipes
open Ranvier.Build.Tui

let maintenance name action =
    stage name { proc { action () } }

let build =
    stage "build solution" { cmd $"dotnet build Ranvier.Plume.slnx -c Release --nologo" }

let tests =
    stage "run unfiltered test suites" {
        for project in Directory.GetFiles (Path.Combine (Maintenance.root, "tests"), "*.fsproj", SearchOption.AllDirectories) do
            for framework in Maintenance.frameworksOf project do
                cmd $"dotnet run -c Release --no-build --framework {framework} --project {project} -- --summary"
    }

let pack =
    stage "pack both library families" {
        for trace in [ "false"; "true" ] do
            for id in [ "Ranvier.Plume"; "Ranvier.Plume.View" ] do
                cmd
                    $"dotnet pack src/{id}/{id}.fsproj -c Release -p:RanvierTrace={trace} --artifacts-path artifacts/build-{trace} -o artifacts/packages"
    }

let inspect directory =
    proc {
        let! ctx = Proc.context
        let dir = Path.GetFullPath (directory, ctx.WorkDir)

        if Directory.GetFiles(dir, "*.nupkg").Length <> 4 then
            failwith ("Expected four packages in " + dir)

        for assembly in [ "Ranvier.Plume"; "Ranvier.Plume.View" ] do
            let! versionText =
                cmd $"dotnet msbuild src/{assembly}/{assembly}.fsproj -getProperty:Version"
                |> Proc.text

            let version = versionText.Trim ()

            for suffix in [ ""; ".Traced" ] do
                let id = assembly + suffix
                let path = Path.Combine (dir, id + "." + version + ".nupkg")
                use archive = ZipFile.OpenRead path

                let entry name =
                    match archive.GetEntry name with
                    | null -> failwith (id + " missing " + name)
                    | e -> e

                use stream = (entry (id + ".nuspec")).Open()
                let meta = (XDocument.Load stream).Root

                let name s =
                    meta.Name.Namespace + s

                let metadata = meta.Element (name "metadata")

                if
                    metadata.Element(name "id").Value <> id
                    || metadata.Element(name "version").Value <> version
                then
                    failwith ("Unexpected identity in " + path)

                for file in [ "README.md"; "licenses/Ranvier.Plume/LICENSE" ] do
                    entry file |> ignore

                for tfm in [ "net8.0"; "net10.0" ] do
                    for extension in [ "xml"; "dll" ] do
                        entry $"lib/{tfm}/{assembly}.{extension}"
                        |> ignore

                let required =
                    if assembly = "Ranvier.Plume.View" then
                        [
                            "Ranvier.Plume", "[" + version + "]"
                            "Ranvier.View", "0.9.0"
                            "Ranvier.View.Dom", "0.9.0"
                            "Ranvier.Css", "0.4.0"
                            "Ranvier.Css.View", "0.4.1"
                            "Ranvier.Keyboard.Dom", "0.3.0"
                        ]
                    else
                        entry "fable/Keymap.fs" |> ignore
                        [ "Ranvier", "0.2.7"; "Ranvier.Keyboard", "0.3.0" ]

                for group in metadata.Element(name "dependencies").Elements(name "group") do
                    let dependencies =
                        group.Elements (name "dependency")
                        |> Seq.map (fun el -> el.Attribute(XName.Get "id").Value, el.Attribute(XName.Get "version").Value)
                        |> Map.ofSeq

                    for KeyValue (dep, _) in dependencies do
                        if
                            dep.StartsWith ("Ranvier", StringComparison.Ordinal)
                            && dep.EndsWith (".Traced", StringComparison.Ordinal)
                               <> (suffix = ".Traced")
                        then
                            failwith (id + " has a mismatched dependency " + dep)

                    for dep, expected in required do
                        if
                            Map.tryFind (dep + suffix) dependencies
                            <> Some expected
                        then
                            failwith (
                                id
                                + " has an unexpected dependency on "
                                + dep
                                + suffix
                            )

                ctx.WriteLine ("Verified " + id + " " + version)
    }

let run writeJson argv =
    runCli (if Array.isEmpty argv then [| "ci" |] else argv) {
        cliName "build.sh"
        description "Build, verify and package Ranvier.Plume"
        tui
        Release.commands
        command "proofs" { Measurements.proofs }
        command "compare-editor" { Measurements.compare writeJson }
        Measurements.benchmark "bench-reader"
        Measurements.benchmark "bench-retention"
        Measurements.benchmark "bench-text"
        Measurements.benchmark "bench-search"
        command "build" { build }
        command "test" { tests }

        command "ci" {
            build
            tests
        }

        command "check" { maintenance "check Debug references" Maintenance.check }
        command "dev" { maintenance "verify hot reload" Maintenance.dev }
        command "traced" { maintenance "test traced libraries" Maintenance.traced }
        command "acceptance" { maintenance "check dossier criteria" Maintenance.acceptance }
        command "red" { maintenance "verify historical failures" Maintenance.red }

        command "widths" {
            stage "verify Unicode widths" {
                let! path = Arg.string "file"
                proc { Maintenance.widths path }
            }
        }

        command "pack" {
            pack
            stage "inspect packages" { inspect "artifacts/packages" }
        }

        command "docs" { stage "strict documentation" { cmd $"dotnet run --project docs/docs.fsproj -c Release -- build --strict" } }

        command "format" {
            stage "restore tools" { cmd $"dotnet tool restore" }

            Dotnet.Stages.fantomas
                {
                    Root = Maintenance.root
                    Paths = [ "Build" ]
                    BatchMaxChars = Dotnet.DefaultBatchMaxChars
                }
        }
    }

[<EntryPoint>]
let main argv =
    let reportOnly =
        argv |> Array.tryHead = Some "compare-editor"
        && not (
            argv
            |> Array.exists (fun value -> List.contains value [ "--help"; "-h"; "--explain"; "--schema"; "--ai"; "--json" ])
        )

    if reportOnly then
        let stdout = Console.Out

        try
            Console.SetOut Console.Error
            run (Some stdout.WriteLine) argv
        finally
            Console.SetOut stdout
    else
        run None argv
