#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)"
cd "$ROOT_DIR"

echo "==> Validating docs/plan_dag.md structure"
"$ROOT_DIR/tooling/scripts/validate-plan-dag.sh" "$ROOT_DIR/docs/plan_dag.md"

echo "==> Checking CI manifest completeness"
python3 "$ROOT_DIR/tooling/scripts/check-ci-manifest.py"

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
dotnet run --project benchmarks/laeradr-peripherals/Laeradr.Peripherals.Benchmarks/Laeradr.Peripherals.Benchmarks.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/laeradr-audio/Laeradr.Peripherals.Audio.Benchmarks/Laeradr.Peripherals.Audio.Benchmarks.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/network-cache/Hermjoll.Network.CacheEngine.Benchmarks/Hermjoll.Network.CacheEngine.Benchmarks.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/hardware-network/Hermjoll.HardwareNetwork.Benchmarks/Hermjoll.HardwareNetwork.Benchmarks.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/os-microkernel/Hermjoll.OS.Microkernel.Benchmarks/Hermjoll.OS.Microkernel.Benchmarks.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/os-persistence/Hermjoll.OS.Persistence.Benchmarks/Hermjoll.OS.Persistence.Benchmarks.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/os-identity-payments/Hermjoll.OS.IdentityPayments.Benchmarks/Hermjoll.OS.IdentityPayments.Benchmarks.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/os-integration/Hermjoll.OS.Integration.Benchmarks/Hermjoll.OS.Integration.Benchmarks.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/os-ux-shell/Hermjoll.OS.UxShell.Benchmarks/Hermjoll.OS.UxShell.Benchmarks.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/laeradr-scaled-sim/Laeradr.ScaledSim.Benchmarks/Laeradr.ScaledSim.Benchmarks.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/verdandi-stdlib/Verdandi.Stdlib.Benchmarks/Verdandi.Stdlib.Benchmarks.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/os-native-kernel/Hermjoll.Native.Kernel.Benchmarks/Hermjoll.Native.Kernel.Benchmarks.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/os-native-net-persist/Hermjoll.Native.NetPersist.Benchmarks/Hermjoll.Native.NetPersist.Benchmarks.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/os-native-idpay/Hermjoll.Native.IdPay.Benchmarks/Hermjoll.Native.IdPay.Benchmarks.csproj \
  --configuration Release --no-build
dotnet run --project benchmarks/os-native-ux/Hermjoll.Native.Ux.Benchmarks/Hermjoll.Native.Ux.Benchmarks.csproj \
  --configuration Release --no-build

echo "==> All verification checks passed."
