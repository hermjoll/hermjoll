#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)"
cd "$ROOT_DIR"

echo "==> Validating docs/plan_dag.md structure"
node -e '
  import("./.github/skills/make-no-mistakes/src/plan.ts").then(({ buildPlanState }) => {
    const fs = require("node:fs");
    const state = buildPlanState(fs.readFileSync("docs/plan_dag.md", "utf8"));
    console.log({ title: state.title, total: state.summary.total, subdagParents: state.summary.subdagParents, problems: state.problems });
    if (state.problems.length > 0 || state.summary.subdagParents !== state.summary.total) process.exit(1);
  });
'

echo "==> Restoring .NET dependencies"
dotnet restore Hermjoll.slnx

echo "==> Checking formatting (dotnet format --verify-no-changes)"
dotnet format Hermjoll.slnx --verify-no-changes --no-restore

echo "==> Building Release solution"
dotnet build Hermjoll.slnx --configuration Release --no-restore

echo "==> Running unit tests with code coverage"
rm -rf TestResults
dotnet test Hermjoll.slnx --configuration Release --no-build \
  --collect:"XPlat Code Coverage" \
  --results-directory TestResults

echo "==> Running separate-tree 1x -> 8x scaling benchmarks (Release)"
dotnet run --project benchmarks/harness/Hermjoll.Benchmarks.Runner/Hermjoll.Benchmarks.Runner.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/verdandi-frontend/Verdandi.Frontend.Benchmarks/Verdandi.Frontend.Benchmarks.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/verdandi-interpreter/Verdandi.Interpreter.Benchmarks/Verdandi.Interpreter.Benchmarks.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/laeradr-isa/Laeradr.Isa.Benchmarks/Laeradr.Isa.Benchmarks.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/verdandi-compiler/Verdandi.Compiler.Benchmarks/Verdandi.Compiler.Benchmarks.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/laeradr-simulator/Laeradr.Simulator.Benchmarks/Laeradr.Simulator.Benchmarks.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/end-to-end-sim/Hermjoll.EndToEnd.Benchmarks/Hermjoll.EndToEnd.Benchmarks.csproj \
  --configuration Release --no-build

echo "==> All verification checks passed."
