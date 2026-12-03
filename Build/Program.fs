module Org.Build

open System
open System.IO
open Ranvier.Build
open Ranvier.Build.Recipes
open Ranvier.Build.Tui

let rec findRoot (directory: DirectoryInfo) =
    if File.Exists(Path.Combine(directory.FullName, "scripts/triage/triage.cjs")) then
        directory.FullName
    elif isNull directory.Parent then
        failwith "Cannot locate the triage repository."
    else
        findRoot directory.Parent

let root = findRoot (DirectoryInfo AppContext.BaseDirectory)
let branch = "triage/issue-labeler"

type Proposal =
    {
        Title: string
        Body: string
        CommitBody: string
    }

let shared =
    {
        Title = "feat(triage): label and route new issues with Claude Haiku"
        Body =
            "Adds the shared issue triage that every ranvier-org repository calls. One Claude Haiku 5.5 call per new or reopened issue (about $0.001) applies `type:`, `area:`, `lane:` and `size:` labels from `scripts/triage/taxonomy.cjs`, checks for duplicates across the org, and comments only for outside reporters with a likely duplicate or missing reproduction details.\n\nBefore merging:\n- [ ] Org secret `ANTHROPIC_API_KEY` from a Console workspace with a spend limit\n- [ ] Labels created with `GH_TOKEN=$(gh auth token) node scripts/triage/sync-labels.cjs --apply`\n\nDetails and safety notes are in `scripts/triage/README.md`. Tests: `node --test scripts/triage/triage.test.cjs`."
        CommitBody = "Reusable workflow, org workflow template, label taxonomy and sync script, and tests."
    }

let caller =
    {
        Title = "ci: triage new issues with the shared ranvier-org workflow"
        Body =
            "Calls the shared triage workflow in ranvier-org/.github for new and reopened issues. Merge after the .github PR.\n\nTo try it first: Actions → Triage → Run workflow with an issue number. Manual runs are dry runs by default and only write the job summary."
        CommitBody =
            "Calls ranvier-org/.github/.github/workflows/triage.yml on opened and reopened issues, with a manual dry-run trigger."
    }

let copy relative destination checkout =
    let target = Path.Combine(checkout, destination)
    Directory.CreateDirectory(Path.GetDirectoryName target) |> ignore
    File.Copy(Path.Combine(root, relative), target, true)

let installShared checkout =
    let files =
        [
            ".github/workflows/triage.yml"
            "workflow-templates/triage.yml"
            "workflow-templates/triage.properties.json"
            "scripts/triage/README.md"
            "build.sh"
            "build.cmd"
            "Build/Build.fsproj"
            "Build/Program.fs"
            "Build/bootstrap.py"
            ".config/dotnet-tools.json"
        ]

    for relative in files do
        copy relative relative checkout

    for script in Directory.GetFiles(Path.Combine(root, "scripts/triage"), "*.cjs") do
        let relative = Path.GetRelativePath(root, script)
        copy relative relative checkout

let openProposal scratch repository proposal install =
    let slug = "ranvier-org/" + repository
    let checkout = Path.Combine(scratch, repository)

    let git args =
        Cmd.exec "git" ("-C" :: checkout :: args)

    proc {
        let! remote =
            Cmd.exec "git" [ "ls-remote"; "--exit-code"; "--heads"; "https://github.com/" + slug; branch ]
            |> Proc.attempt

        if remote.ExitCode = 0 then
            do! Proc.notice ("Skipping existing branch in " + slug)
        elif remote.ExitCode <> 2 then
            do! Proc.fail ("Cannot inspect remote branch for " + slug + ": " + remote.Stderr)
        else
            do!
                Cmd.exec "gh" [ "repo"; "clone"; slug; checkout; "--"; "--depth"; "1"; "-q" ]
                |> Proc.run

            do! git [ "checkout"; "-q"; "-b"; branch ] |> Proc.run
            install checkout
            do! git [ "add"; "-A" ] |> Proc.run

            do!
                git
                    [
                        "commit"
                        "-q"
                        "-m"
                        proposal.Title
                        "-m"
                        proposal.CommitBody
                        "-m"
                        "Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>"
                    ]
                |> Proc.run

            do! git [ "push"; "-q"; "-u"; "origin"; branch ] |> Proc.run

            let! _ =
                git [ "ls-remote"; "--exit-code"; "origin"; "refs/heads/" + branch ]
                |> Proc.text

            let body =
                proposal.Body
                + "\n\n🤖 Generated with [Claude Code](https://claude.com/claude-code)"

            do!
                Cmd.exec
                    "gh"
                    [
                        "pr"
                        "create"
                        "--repo"
                        slug
                        "--head"
                        branch
                        "--title"
                        proposal.Title
                        "--body"
                        body
                    ]
                |> Proc.run
    }

let openProposals =
    proc {
        do! Cmd.exec "gh" [ "auth"; "status" ] |> Proc.run
        let scratch = Directory.CreateTempSubdirectory "triage-"

        try
            do! openProposal scratch.FullName ".github" shared installShared

            for repository in
                [
                    "Ranvier"
                    "Ranvier.View"
                    "Ranvier.WebCore"
                    "Ranvier.Css"
                    "Ranvier.Persistence"
                    "Ranvier.Docs"
                    "Ranvier.Examples"
                ] do
                do!
                    openProposal
                        scratch.FullName
                        repository
                        caller
                        (copy "workflow-templates/triage.yml" ".github/workflows/triage.yml")
        finally
            scratch.Delete(true)
    }

[<EntryPoint>]
let main argv =
    let apply = Opt.flag "--apply" |> Opt.description "Apply label updates"

    let tests =
        stage "triage tests" { cmd $"node --test scripts/triage/triage.test.cjs" }

    runCli argv {
        cliName "build.sh"
        workdir root
        tui
        command "build" { cmd $"dotnet build Build/Build.fsproj -c Release" }
        command "test" { tests }
        command "ci" { tests }

        command "format" {
            stage "restore formatter" { cmd $"dotnet tool restore" }

            Dotnet.Stages.fantomas
                {
                    Root = root
                    Paths = [ "Build/Program.fs" ]
                    BatchMaxChars = Dotnet.DefaultBatchMaxChars
                }
        }

        command "sync-labels" {
            stage "synchronize repository labels" {
                let! commitChanges = apply

                Cmd.exec
                    "node"
                    ([ "scripts/triage/sync-labels.cjs" ]
                     @ (if commitChanges then [ "--apply" ] else []))
            }
        }

        command "open-prs" { stage "open shared and caller triage proposals" { openProposals } }
    }
