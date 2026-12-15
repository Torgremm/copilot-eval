"""Linux-only, offline C# probe runner. Never invoke a worker-supplied project or shell."""
import os
from pathlib import Path
import select
import subprocess
import tempfile
import time


# Constant, not formatted with any case data. The compiler and candidate run
# inside the same disposable namespace. Only the candidate can read stdin.
RUN = """
for file in /sdk/packs/Microsoft.NETCore.App.Ref/8.*/ref/net8.0/*.dll; do
    echo "-r:$file"
done > /tmp/refs
/sdk/dotnet /sdk/sdk/8.*/Roslyn/bincore/csc.dll -nologo -noconfig -nostdlib \
    -target:exe -out:/tmp/Case.dll @/tmp/refs /src/*.cs </dev/null >&2
exec /sdk/dotnet exec --runtimeconfig /src/Case.runtimeconfig.json /tmp/Case.dll
"""
CONFIG = '{"runtimeOptions":{"tfm":"net8.0","framework":{"name":"Microsoft.NETCore.App","version":"8.0.0"}}}'


def command(sdk, source):
    # One private network namespace, with no external interfaces. Bubblewrap
    # adds PID, mount, user, IPC and UTS separation. No host home or repository.
    mounts = []
    for item in ("dotnet", "host", "shared/Microsoft.NETCore.App", "sdk", "packs/Microsoft.NETCore.App.Ref"):
        mounts.extend(["--ro-bind", sdk / item, "/sdk/" + item])
    return [
        "/usr/bin/prlimit", "--as=4294967296", "--core=0", "--nproc=192",
        "--nofile=256", "--cpu=25", "--",
        "/usr/bin/unshare", "--net", "--user", "--map-current-user", "--",
        "/usr/bin/bwrap", "--unshare-user", "--disable-userns", "--unshare-pid",
        "--unshare-ipc", "--unshare-uts", "--new-session", "--die-with-parent",
        "--cap-drop", "ALL", "--ro-bind", "/usr/lib/x86_64-linux-gnu", "/lib/x86_64-linux-gnu",
        "--ro-bind", "/usr/lib64", "/lib64", "--ro-bind", "/usr/bin/dash", "/sh",
        *mounts, "--ro-bind", source, "/src",
        "--proc", "/proc", "--remount-ro", "/proc",
        "--dev", "/dev", "--remount-ro", "/dev",
        "--size", "134217728", "--perms", "1777", "--tmpfs", "/tmp", "--remount-ro", "/",
        "--clearenv", "--setenv", "HOME", "/tmp", "--setenv", "PATH", "/sdk",
        "--setenv", "DOTNET_ROOT", "/sdk", "--setenv", "DOTNET_CLI_TELEMETRY_OPTOUT", "1",
        "--setenv", "DOTNET_NOLOGO", "1", "--setenv", "DOTNET_EnableDiagnostics", "0",
        "--setenv", "DOTNET_PROCESSOR_COUNT", "1", "--setenv", "DOTNET_GCHeapHardLimit", "10000000",
        "--chdir", "/src", "/sh", "-ec", RUN,
    ]


def exchange(process, inputs, timeout):
    # Input fits one Linux pipe write. Never buffer arbitrary child output.
    end = time.monotonic() + timeout
    process.stdin.write(inputs)
    process.stdin.close()
    result = bytearray()
    while select.select([process.stdout], [], [], max(0, end - time.monotonic()))[0]:
        block = os.read(process.stdout.fileno(), 4097)
        if not block:
            if process.wait(timeout=max(0, end - time.monotonic())) != 0:
                raise RuntimeError("Namespace setup, compile or execution failed")
            return bytes(result)
        result.extend(block)
        if len(result) > 4096:
            raise OverflowError("Excessive probe output")
    raise TimeoutError("Probe deadline exceeded")


def run(sdk, sources, inputs, timeout=40):
    """Compile fixed source bytes + a candidate, return raw observations, never a verdict."""
    if os.geteuid() == 0 or not sdk.is_absolute() or not (sdk / "dotnet").is_file():
        raise ValueError("Run unprivileged with an absolute path to a dedicated .NET 8 SDK")
    for item in ("sdk/8.*/Roslyn/bincore/csc.dll", "packs/Microsoft.NETCore.App.Ref/8.*/ref/net8.0"):
        if len(list(sdk.glob(item))) != 1:
            raise ValueError("Expected exactly one compiler and reference pack for .NET 8")
    if not 0 < len(sources) <= 512 or sum(map(len, sources)) > 4 * 1024 * 1024:
        raise ValueError("Expected a small, fixed source set")
    if len(inputs) > 4096 or not 0 < timeout <= 40:
        raise ValueError("Probe budget exceeded")
    with tempfile.TemporaryDirectory() as temp:
        source = Path(temp)
        for i, data in enumerate(sources):
            (source / f"File{i}.cs").write_bytes(data)
        (source / "Case.runtimeconfig.json").write_text(CONFIG)
        with subprocess.Popen(command(sdk, source), env={}, cwd="/", close_fds=True,
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                              stderr=subprocess.DEVNULL) as process:
            try:
                return exchange(process, inputs, timeout)
            finally:
                if process.poll() is None:
                    process.kill()  # --die-with-parent + private PID namespace
