#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

mkdir -p "$scratch/repo" "$scratch/check"
git -C "$scratch/repo" init -q
git -C "$scratch/repo" config user.name "Case fixture"
git -C "$scratch/repo" config user.email "case-fixture@example.invalid"
printf 'before\n' > "$scratch/repo/sample.txt"
git -C "$scratch/repo" add sample.txt
git -C "$scratch/repo" commit -qm "baseline"
base=$(git -C "$scratch/repo" rev-parse HEAD)

printf 'middle\n' > "$scratch/repo/middle.txt"
git -C "$scratch/repo" add middle.txt
git -C "$scratch/repo" commit -qm "Intermediate maintenance"
intermediate=$(git -C "$scratch/repo" rev-parse HEAD)

printf 'after\n' > "$scratch/repo/sample.txt"
git -C "$scratch/repo" add sample.txt
git -C "$scratch/repo" commit -m "Fix greeting" -m "Requirements: preserve the existing file format."
reference=$(git -C "$scratch/repo" rev-parse HEAD)

cat > "$scratch/check/CasePreparation.Smoke.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="$PWD/CasePreparation/CasePreparation.cs" Link="CasePreparation.cs" />
  </ItemGroup>
</Project>
EOF

cat > "$scratch/check/Program.cs" <<'CS'
using Eval.CasePreparation;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

var repo = args[0];
var baseSha = args[1];
var intermediateSha = args[2];
var referenceSha = args[3];
var resolver = new GitCaseResolver(repo);
var resolved = await resolver.ResolveAsync(referenceSha);
Check(resolved.BaseCommit == intermediateSha, "default base must be the exact first parent");
Check(resolved.ReferenceCommit == referenceSha, "reference SHA must be resolved to full commit ID");
Check(resolved.Subject == "Fix greeting", "subject must be extracted separately");
Check(resolved.Body.Contains("Requirements: preserve", StringComparison.Ordinal), "body must be extracted");

var explicitBase = await resolver.ResolveAsync(referenceSha, baseSha);
Check(explicitBase.BaseCommit == baseSha && explicitBase.BaseCommit != resolved.BaseCommit,
    "explicit non-default base must be honored");

var frozen = CaseDescriptor.Freeze(
    resolved,
    "  Preserve existing format.\r\nKeep output readable.  ",
    "authored-fixture",
    "fixture:content-check",
    baseCheckPassed: false,
    referenceCheckPassed: true,
    frozenAtUtc: DateTimeOffset.UnixEpoch);
Check(frozen.Prompt == "Preserve existing format.\nKeep output readable.", "prompt should normalize once");
Check(frozen.Qualification == "qualified", "check failing on base and passing on reference qualifies");
var worker = frozen.ForWorker();
Check(worker.StartingCommit == baseSha && worker.Prompt == frozen.Prompt, "worker receives base and prompt");
Check(!typeof(WorkerCase).GetProperties().Any(p => p.Name.Contains("Reference", StringComparison.OrdinalIgnoreCase)),
    "worker projection must not expose reference details");

var ungraded = CaseDescriptor.Freeze(resolved, "do the task", "prewritten");
Check(ungraded.Qualification == "ungraded", "missing check results must be ungraded");
Check(QualificationResult.Evaluate("x", false, false).Status == "rejected", "check failing on both revisions is rejected");
Check(QualificationResult.Evaluate("x", true, true).Status == "rejected", "check passing on both revisions is rejected");

var descriptorPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "case.json");
await frozen.SaveNewAsync(descriptorPath);
var loaded = await CaseDescriptor.LoadAsync(descriptorPath);
Check(loaded.PromptSha256 == frozen.PromptSha256 && loaded.Prompt == frozen.Prompt, "persisted prompt must round-trip");
var collision = false;
try { await frozen.SaveNewAsync(descriptorPath); }
catch (IOException) { collision = true; }
Check(collision, "save must not overwrite an existing frozen descriptor");
var json = await File.ReadAllTextAsync(descriptorPath);
await File.WriteAllTextAsync(descriptorPath, json.Replace("Preserve existing format.", "Different prompt.", StringComparison.Ordinal));
var tamperingRejected = false;
try { await CaseDescriptor.LoadAsync(descriptorPath); }
catch (InvalidDataException) { tamperingRejected = true; }
Check(tamperingRejected, "loading must detect prompt edits after freeze");

var rootFailure = false;
try { await resolver.ResolveAsync(baseSha); }
catch (InvalidOperationException e) when (e.Message.Contains("explicit --base", StringComparison.Ordinal)) { rootFailure = true; }
Check(rootFailure, "root commits must require an explicit base");
Console.WriteLine("case-preparation smoke tests passed");
CS

dotnet run --project "$scratch/check/CasePreparation.Smoke.csproj" -- "$scratch/repo" "$base" "$intermediate" "$reference"
