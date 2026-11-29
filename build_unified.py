import subprocess, os, sys

# 以脚本所在目录为工作目录，便于在任意机器 / CI runner 上直接运行
base = os.path.dirname(os.path.abspath(__file__))
os.chdir(base)
csc_candidates = [
    r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe",
    r"C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe",
]
csc = next((p for p in csc_candidates if os.path.isfile(p)), None)
if not csc:
    print("ERROR: .NET Framework 4 csc.exe not found.")
    sys.exit(1)

cmd = [
    csc, "/nologo", "/target:winexe", "/out:ClinkKeepAlive.exe",
    "/main:UnifiedMain",
    "/reference:System.dll",
    "/reference:System.Windows.Forms.dll",
    "/reference:System.Drawing.dll",
    "/reference:System.Numerics.dll",
    "/reference:System.Core.dll",
    "UnifiedMain.cs",
    "KeepAliveTray.cs",
    "ClinkKeepAlive.cs",
]

r = subprocess.run(cmd, capture_output=True, text=True, encoding="gbk", errors="replace")
print("EXITCODE=", r.returncode)
print("STDOUT:")
print(r.stdout)
print("STDERR:")
print(r.stderr)
sys.exit(r.returncode)
