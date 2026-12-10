"""三端真实 EOS 跨端联机（3 夹具 + 1 同参人机，企业扩四人局）自动化编排与日志采集脚本。"""
import argparse
import base64
import hashlib
import http.server
import json
import os
import pathlib
import posixpath
import shutil
import socketserver
import subprocess
import sys
import threading
import time
import urllib.parse

PROJECT_ROOT = pathlib.Path(__file__).resolve().parents[2]
sys.path.insert(0, str(PROJECT_ROOT / "tmp" / "eos-ssh-lib"))
import paramiko

HDC_EXE = r"C:\Users\wzy\AppData\Local\OpenHarmony\Sdk\20\toolchains\hdc.exe"
if not os.path.exists(HDC_EXE):
    HDC_EXE = r"D:\DevEco Studio\sdk\default\openharmony\toolchains\hdc.exe"
TABLET_TARGET = "39HUN24810G01805"
REMOTE_HOST = "192.168.90.212"
DEFAULT_LAB_CONFIG = pathlib.Path(os.environ["LOCALAPPDATA"]) / "NoMadCity" / "EosLab" / "crossplay-fixture-lab.json"


def psquote(text: str) -> str:
    return "'" + text.replace("'", "''") + "'"


def load_ssh_cred():
    ps = r"""
$ErrorActionPreference = 'Stop'
$cred = Import-Clixml -LiteralPath "$env:LOCALAPPDATA\NoMadCity\EosLab\ssh-wzy-192.168.90.212.clixml"
$bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($cred.Password)
try {
    $obj = @{
        user = $cred.UserName
        pass = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
    }
    [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
    [Console]::Write(($obj | ConvertTo-Json -Compress))
} finally {
    [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
}
"""
    enc = base64.b64encode(ps.encode("utf-16le")).decode()
    raw = subprocess.check_output(["powershell.exe", "-NoProfile", "-NonInteractive", "-EncodedCommand", enc])
    data = json.loads(raw.decode("utf-8"))
    return data["user"].split("\\")[-1], data["pass"]


class RemotePcSession:
    def __init__(self, host: str):
        self.host = host
        user, password = load_ssh_cred()
        self.conn = paramiko.SSHClient()
        known_hosts = pathlib.Path.home() / ".ssh" / "known_hosts"
        if known_hosts.exists():
            self.conn.load_host_keys(str(known_hosts))
        for attempt in range(3):
            try:
                self.conn.connect(
                    host,
                    username=user,
                    password=password,
                    allow_agent=False,
                    look_for_keys=False,
                    timeout=15,
                    banner_timeout=25,
                    auth_timeout=25,
                )
                break
            except Exception:
                if attempt == 2:
                    raise
                time.sleep(1.5)
        del password
        self.conn.get_transport().set_keepalive(20)
        self.sftp = self.conn.open_sftp()

    def run_ps(self, script: str, timeout: int = 60) -> str:
        full = (
            "$ProgressPreference='SilentlyContinue';"
            "$ErrorActionPreference='Stop';"
            "[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false);"
            f"try {{ & {{ {script} }} }} catch {{ [Console]::Error.WriteLine($_.Exception.Message); exit 1 }}; exit 0"
        )
        enc = base64.b64encode(full.encode("utf-16le")).decode()
        inp, out, err = self.conn.exec_command("powershell.exe -NoProfile -NonInteractive -EncodedCommand " + enc, timeout=timeout)
        inp.channel.shutdown_write()
        stdout = out.read().decode("utf-8", "replace").strip()
        stderr = err.read().decode("utf-8", "replace").strip()
        code = out.channel.recv_exit_status()
        if code != 0:
            raise RuntimeError(f"Remote PowerShell failed ({code}): {stderr or stdout}")
        return stdout

    def close(self):
        try:
            self.sftp.close()
        except Exception:
            pass
        try:
            self.conn.close()
        except Exception:
            pass


def sha256_file(path: pathlib.Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        while True:
            chunk = f.read(1024 * 1024)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest().upper()


def sync_build_to_remote(rpc: RemotePcSession, local_build: pathlib.Path, remote_build_dir: str):
    local_files = []
    for p in sorted(local_build.rglob("*")):
        if p.is_file():
            rel = p.relative_to(local_build).as_posix()
            local_files.append((rel, p.stat().st_size, sha256_file(p), p))

    remote_manifest_json = rpc.run_ps(
        f"$dir={psquote(remote_build_dir)};"
        "if(!(Test-Path -LiteralPath $dir)){'{}';return};"
        "$m=@{};"
        "Get-ChildItem -LiteralPath $dir -Recurse -File | ForEach-Object{"
        "$rel=$_.FullName.Substring($dir.Length).TrimStart('\\','/').Replace('\\','/');"
        "$m[$rel]=@{size=$_.Length;sha=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToUpperInvariant()}"
        "};"
        "$m|ConvertTo-Json -Compress -Depth 3",
        timeout=180,
    )
    remote_manifest = json.loads(remote_manifest_json) if remote_manifest_json else {}

    to_upload = []
    expected_rels = set()
    for rel, size, sha, path in local_files:
        expected_rels.add(rel)
        entry = remote_manifest.get(rel)
        if entry and int(entry.get("size", -1)) == size and str(entry.get("sha", "")).upper() == sha:
            continue
        to_upload.append((rel, path))

    stale = [rel for rel in remote_manifest.keys() if rel not in expected_rels]
    if stale:
        for s in stale:
            try:
                rpc.sftp.remove(remote_build_dir + "/" + s)
            except IOError:
                pass

    print(f"[RemoteSync] Total={len(local_files)} NeedUpload={len(to_upload)} RemovedStale={len(stale)}", flush=True)
    if to_upload:
        needed_dirs = sorted({posixpath.dirname(remote_build_dir + "/" + rel) for rel, _ in to_upload})
        created_dirs = set()
        for d in needed_dirs:
            cur = ""
            for part in d.split("/"):
                if not part:
                    continue
                cur = f"{cur}/{part}" if cur else part
                if cur.endswith(":") or cur in created_dirs:
                    continue
                try:
                    rpc.sftp.stat(cur)
                except IOError:
                    try:
                        rpc.sftp.mkdir(cur)
                    except IOError:
                        pass
                created_dirs.add(cur)
        for idx, (rel, path) in enumerate(to_upload, 1):
            dst = remote_build_dir + "/" + rel
            rpc.sftp.put(str(path), dst)
            if idx % 50 == 0 or idx == len(to_upload):
                print(f"[RemoteSync] Uploaded {idx}/{len(to_upload)}", flush=True)


def hdc_run(*args, timeout=15) -> str:
    res = subprocess.run([HDC_EXE, "-t", TABLET_TARGET, *args], capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=timeout)
    if res.returncode != 0:
        raise RuntimeError(f"hdc {' '.join(args)} failed: {res.stdout} {res.stderr}")
    return res.stdout


def refresh_tablet_awake(power_log: pathlib.Path) -> dict:
    hdc_run("shell", "power-shell", "wakeup")
    hdc_run("shell", "power-shell", "timeout", "-o", "7200000")
    pm = hdc_run("shell", "hidumper -s 3301 -a -s")
    bat = hdc_run("shell", "hidumper -s 3302 -a -i")
    awake = "Current State: AWAKE" in pm
    override_ok = "OverrideTimeout=7200000ms" in pm
    cap = None
    temp = None
    charging = None
    for line in bat.splitlines():
        s = line.strip()
        if s.startswith("capacity:"):
            cap = int(s.split(":", 1)[1].strip())
        elif s.startswith("temperature:"):
            temp = int(s.split(":", 1)[1].strip()) / 10.0
        elif s.startswith("chargingStatus:"):
            charging = int(s.split(":", 1)[1].strip())
    rec = {
        "utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "awake": awake,
        "override7200s": override_ok,
        "capacityPct": cap,
        "temperatureC": temp,
        "chargingStatus": charging,
    }
    with power_log.open("a", encoding="utf-8") as f:
        f.write(json.dumps(rec, ensure_ascii=False) + "\n")
    if not awake or not override_ok:
        raise RuntimeError(f"Tablet failed awake/timeout verification: {rec}")
    return rec


class CoordinatorState:
    def __init__(self, out_dir: pathlib.Path, key: str, session_cfg: dict):
        self.out_dir = out_dir
        self.key = key
        self.session_cfg = session_cfg
        self.lock = threading.Lock()
        self.room_code_bytes = None
        self.peer_statuses = {}
        self.peer_files = {}
        self.tablet_connected = threading.Event()
        self.chunk_locks = {}

    def get_chunk_lock(self, rel_key: str) -> threading.Lock:
        with self.lock:
            lk = self.chunk_locks.get(rel_key)
            if lk is None:
                lk = threading.Lock()
                self.chunk_locks[rel_key] = lk
            return lk


class ThreadingHTTPServer(socketserver.ThreadingMixIn, http.server.HTTPServer):
    daemon_threads = True
    allow_reuse_address = True


def make_handler(state: CoordinatorState):
    class Handler(http.server.BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, format, *args):
            return

        def _check_key(self) -> bool:
            provided = self.headers.get("X-Crossplay-Key", "")
            if provided != state.key:
                self._send(403, b'{"error":"forbidden"}')
                return False
            return True

        def _read_body(self) -> bytes:
            length = int(self.headers.get("Content-Length", "0"))
            if length <= 0:
                return b""
            data = bytearray()
            while len(data) < length:
                chunk = self.rfile.read(length - len(data))
                if not chunk:
                    break
                data.extend(chunk)
            return bytes(data)

        def _send(self, code: int, body: bytes, content_type: str = "application/json"):
            self.send_response(code)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Connection", "close")
            self.end_headers()
            if body:
                self.wfile.write(body)

        def do_GET(self):
            if not self._check_key():
                return
            parsed = urllib.parse.urlparse(self.path)
            path = urllib.parse.unquote(parsed.path)
            if path == "/session":
                state.tablet_connected.set()
                payload = json.dumps(state.session_cfg, ensure_ascii=False).encode("utf-8")
                self._send(200, payload)
                return
            if path == "/room-code":
                with state.lock:
                    data = state.room_code_bytes
                if data is None:
                    self._send(404, b"")
                else:
                    self._send(200, data)
                return
            if path == "/peer-status":
                with state.lock:
                    snapshot = {k: json.loads(v.decode("utf-8")) for k, v in state.peer_statuses.items()}
                self._send(200, json.dumps(snapshot, ensure_ascii=False).encode("utf-8"))
                return
            if path.startswith("/peer-file/"):
                rel = path[len("/peer-file/") :].lstrip("/")
                with state.lock:
                    data = state.peer_files.get(rel)
                if data is None:
                    self._send(404, b"")
                else:
                    self._send(200, data)
                return
            self._send(404, b"")

        def do_POST(self):
            if not self._check_key():
                return
            parsed = urllib.parse.urlparse(self.path)
            path = urllib.parse.unquote(parsed.path)
            body = self._read_body()
            if path == "/room-code":
                with state.lock:
                    state.room_code_bytes = body
                (state.out_dir / "正式房间号.json").write_bytes(body)
                print(f"[Coordinator] RoomCode published: {body.decode('utf-8', 'replace')}", flush=True)
                self._send(200, b'{"ok":true}')
                return
            if path.startswith("/peer-status/"):
                role = path[len("/peer-status/") :]
                with state.lock:
                    state.peer_statuses[role] = body
                self._send(200, b'{"ok":true}')
                return
            if path.startswith("/peer-file/"):
                rel = path[len("/peer-file/") :].lstrip("/")
                safe_rel = pathlib.PurePosixPath(rel)
                if safe_rel.is_absolute() or ".." in safe_rel.parts:
                    self._send(400, b"")
                    return
                with state.lock:
                    state.peer_files[rel] = body
                target = state.out_dir / pathlib.Path(*safe_rel.parts)
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(body)
                self._send(200, b'{"ok":true}')
                return
            if path.startswith("/upload-chunk/"):
                rest = path[len("/upload-chunk/") :].lstrip("/")
                parts = rest.split("/", 1)
                if len(parts) != 2 or not parts[0] or not parts[1]:
                    self._send(400, b"")
                    return
                role, filename = parts[0], parts[1]
                if "/" in filename or "\\" in filename or ".." in filename:
                    self._send(400, b"")
                    return
                if role == "host":
                    # host 进程本机已直接写入 out_dir/host，避免覆盖或文件锁冲突。
                    self._send(200, b'{"ok":true}')
                    return
                qs = urllib.parse.parse_qs(parsed.query)
                offset = int(qs.get("offset", ["0"])[0])
                target = state.out_dir / role / filename
                target.parent.mkdir(parents=True, exist_ok=True)
                lk = state.get_chunk_lock(f"{role}/{filename}")
                with lk:
                    current_size = target.stat().st_size if target.exists() else 0
                    if offset == current_size:
                        with target.open("ab") as f:
                            f.write(body)
                    elif offset < current_size:
                        # Write non-overlapping tail if retried
                        overlap = current_size - offset
                        if len(body) > overlap:
                            with target.open("ab") as f:
                                f.write(body[overlap:])
                    else:
                        with target.open("r+b" if target.exists() else "wb") as f:
                            f.seek(offset)
                            f.write(body)
                self._send(200, b'{"ok":true}')
                return
            self._send(404, b"")

    return Handler


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--tag", required=True, help="Run tag, e.g. R0")
    parser.add_argument("--win-build", type=pathlib.Path, required=True)
    parser.add_argument("--lab-config", type=pathlib.Path, default=DEFAULT_LAB_CONFIG)
    parser.add_argument("--rule-mode", default="standard")
    parser.add_argument("--expansions", default="enterprise")
    parser.add_argument("--bot-difficulty", default="hard")
    parser.add_argument("--force-pc-eos-data", action="store_true")
    parser.add_argument("--force-relay", action="store_true")
    parser.add_argument("--timeout-seconds", type=int, default=3600)
    args = parser.parse_args()

    out_dir = PROJECT_ROOT / "TestResults" / f"CrossplayAiPerf-{args.tag}"
    if out_dir.exists():
        raise FileExistsError(f"Output directory already exists (never overwrite): {out_dir}")
    out_dir.mkdir(parents=True, exist_ok=False)
    for sub in ("host", "client2", "client3", "host/saves", "host/content", "host/net-root"):
        (out_dir / sub).mkdir(parents=True, exist_ok=True)

    lab_cfg = json.loads(args.lab_config.read_text(encoding="utf-8-sig"))
    coord_host = lab_cfg["host"]
    coord_port = int(lab_cfg["port"])
    coord_key = lab_cfg["key"]

    win_build = args.win_build.resolve(strict=True)
    win_exe = win_build / "tuohuang.exe"
    if not win_exe.is_file():
        raise FileNotFoundError(f"Missing Windows player: {win_exe}")

    power_log = out_dir / "tablet_power.jsonl"
    init_power = refresh_tablet_awake(power_log)
    print(f"[Tablet] Awake={init_power['awake']} Battery={init_power['capacityPct']}% Temp={init_power['temperatureC']}C", flush=True)

    session_cfg = {
        "runId": f"CrossplayAiPerf-{args.tag}",
        "role": "client3",
        "ruleMode": args.rule_mode,
        "expansions": args.expansions,
        "botCount": 1,
        "botDifficulty": args.bot_difficulty,
        "eosForceRelay": bool(args.force_relay),
        "eosDirectOnly": False,
        "skipRoutineCaptures": True,
        "validationFrameRate": None,
    }
    coord_state = CoordinatorState(out_dir, coord_key, session_cfg)
    server = ThreadingHTTPServer(("0.0.0.0", coord_port), make_handler(coord_state))

    stop_awake = threading.Event()

    def awake_loop():
        while not stop_awake.wait(600):
            try:
                refresh_tablet_awake(power_log)
            except Exception as exc:
                print(f"[Tablet] Keep-awake warning: {exc}", flush=True)

    awake_thread = threading.Thread(target=awake_loop, daemon=True)
    awake_thread.start()

    rpc = None
    host_proc = None
    remote_task_name = f"NmcCrossplayAi-{args.tag}"
    remote_base = f"C:/Users/wzy/AppData/Local/NoMadCity/EosLab/CrossplayAiPerf-{args.tag}"
    remote_build_dir = "C:/Users/wzy/AppData/Local/NoMadCity/EosLab/CrossplayFixtureWinBuild"
    remote_exe = remote_build_dir + "/tuohuang.exe"
    try:
        rpc = RemotePcSession(REMOTE_HOST)
        status_json = rpc.run_ps(
            "[PSCustomObject]@{"
            "hostName=$env:COMPUTERNAME;userName=$env:USERNAME;"
            "explorer=@(Get-Process explorer -ErrorAction SilentlyContinue|Select-Object -ExpandProperty SessionId);"
            "logonUI=@(Get-Process LogonUI -ErrorAction SilentlyContinue).Count;"
            "eosConfig=(Test-Path \"$env:LOCALAPPDATA\\NoMadCity\\EOS\\Crossplay-Test.json\");"
            "freeGiB=[math]::Round((Get-PSDrive C).Free/1GB,2)"
            "}|ConvertTo-Json -Compress"
        )
        remote_info = json.loads(status_json)
        print(f"[RemotePC] {remote_info}", flush=True)
        if not remote_info.get("explorer") or remote_info.get("logonUI", 1) > 0:
            raise RuntimeError(f"Remote PC is not unlocked in interactive session: {remote_info}")
        if not remote_info.get("eosConfig"):
            raise RuntimeError("Remote PC missing EOS Crossplay-Test.json")

        # Clean up any leftover tuohuang processes on remote PC
        rpc.run_ps("Get-Process tuohuang -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue")
        sync_build_to_remote(rpc, win_build, remote_build_dir)

        server_thread = threading.Thread(target=server.serve_forever, daemon=True)
        server_thread.start()
        print(f"[Coordinator] Listening on 0.0.0.0:{coord_port} (advertising {coord_host}:{coord_port})", flush=True)

        remote_out = remote_base + "/out"
        remote_saves = remote_base + "/saves"
        remote_content = remote_base + "/content"
        remote_net_root = remote_base + "/net-root"
        remote_trace = remote_out + "/trace.jsonl"
        remote_log = remote_base + "/Player.log"
        rpc.run_ps(
            f"foreach($d in @({psquote(remote_base)},{psquote(remote_out)},{psquote(remote_saves)},{psquote(remote_content)},{psquote(remote_net_root)}))"
            "{ [void][IO.Directory]::CreateDirectory($d) }"
        )

        client2_args = [
            "-screen-fullscreen", "0", "-screen-width", "1280", "-screen-height", "720",
            "-logFile", remote_log.replace("/", "\\"),
            "--yc-eos",
            "--yc-crossplay-eos=true",
            f"--yc-crossplay-coordinator=http://{coord_host}:{coord_port}",
            f"--yc-crossplay-key={coord_key}",
            f"--yc-hotseat-ui-validation-output={remote_out.replace('/', '\\')}",
            "--yc-hotseat-ui-validation-case=network-full-game",
            f"--yc-network-ui-root={remote_net_root.replace('/', '\\')}",
            "--yc-network-ui-role=client2",
            "--yc-network-bot-count=1",
            f"--yc-network-bot-difficulty={args.bot_difficulty}",
            f"--yc-ui-rule-mode={args.rule_mode}",
            f"--yc-campaign-expansions={args.expansions}",
            "--yc-ui-defer-content-differences=true",
            "--yc-amiya-original-viewer=true",
            "--yc-skip-routine-captures=true",
            f"--yc-ui-campaign-path={(remote_out + '/campaign.json').replace('/', '\\')}",
            "--yc-network-observation",
            f"--yc-network-observation-output={remote_trace.replace('/', '\\')}",
            "--yc-network-owner-timing",
            f"--yc-performance-save-root={remote_saves.replace('/', '\\')}",
            f"--yc-test-content-root={remote_content.replace('/', '\\')}",
        ]
        if args.force_pc_eos_data:
            client2_args.append("--yc-test-eos-data")
        if args.force_relay:
            client2_args.append("--yc-eos-force-relay")

        cmdline_client2 = subprocess.list2cmdline(client2_args)
        reg_task = (
            f"Unregister-ScheduledTask -TaskName {psquote(remote_task_name)} -Confirm:$false -ErrorAction SilentlyContinue;"
            "$p = New-ScheduledTaskPrincipal -UserId ([Security.Principal.WindowsIdentity]::GetCurrent().Name) -LogonType Interactive -RunLevel Limited;"
            f"$a = New-ScheduledTaskAction -Execute {psquote(remote_exe.replace('/', '\\'))} -Argument {psquote(cmdline_client2)} -WorkingDirectory {psquote(remote_build_dir.replace('/', '\\'))};"
            f"$null = Register-ScheduledTask -TaskName {psquote(remote_task_name)} -Action $a -Principal $p -Force;"
            f"Start-ScheduledTask -TaskName {psquote(remote_task_name)}"
        )
        rpc.run_ps(reg_task)
        print("[RemotePC] Started client2 via ScheduledTask", flush=True)

        host_out = out_dir / "host"
        host_args = [
            str(win_exe),
            "-screen-fullscreen", "0", "-screen-width", "1280", "-screen-height", "720",
            "-logFile", str(host_out / "Player.log"),
            "--yc-eos",
            "--yc-crossplay-eos=true",
            f"--yc-crossplay-coordinator=http://{coord_host}:{coord_port}",
            f"--yc-crossplay-key={coord_key}",
            f"--yc-hotseat-ui-validation-output={host_out}",
            "--yc-hotseat-ui-validation-case=network-full-game",
            f"--yc-network-ui-root={host_out / 'net-root'}",
            "--yc-network-ui-role=host",
            "--yc-network-bot-count=1",
            f"--yc-network-bot-difficulty={args.bot_difficulty}",
            f"--yc-ui-rule-mode={args.rule_mode}",
            f"--yc-campaign-expansions={args.expansions}",
            "--yc-ui-defer-content-differences=true",
            "--yc-amiya-original-viewer=true",
            "--yc-skip-routine-captures=true",
            f"--yc-ui-campaign-path={host_out / 'campaign.json'}",
            "--yc-network-observation",
            f"--yc-network-observation-output={host_out / 'trace.jsonl'}",
            "--yc-network-owner-timing",
            f"--yc-performance-save-root={host_out / 'saves'}",
            f"--yc-test-content-root={host_out / 'content'}",
        ]
        if args.force_relay:
            host_args.append("--yc-eos-force-relay")

        host_proc = subprocess.Popen(host_args, cwd=str(win_build))
        print(f"[Host] Started PID={host_proc.pid}", flush=True)
        print("[Tablet] Waiting for tablet app to poll /session...", flush=True)

        started_at = time.monotonic()
        last_report = 0.0
        roles = ("host", "client2", "client3")
        final_outcome = None
        while time.monotonic() - started_at < args.timeout_seconds:
            with coord_state.lock:
                first_fail = "首个实例失败.json" in coord_state.peer_files
                done_roles = [r for r in roles if f"报告完成-{r}.json" in coord_state.peer_files]
                statuses = {r: json.loads(coord_state.peer_statuses[r].decode("utf-8")) for r in coord_state.peer_statuses}

            if first_fail:
                print("[Coordinator] Detected 首个实例失败.json! Waiting briefly for fail logs...", flush=True)
                time.sleep(5.0)
                final_outcome = "failed"
                break
            if len(done_roles) == len(roles):
                print("[Coordinator] All 3 roles reported completion!", flush=True)
                time.sleep(3.0)
                final_outcome = "completed"
                break
            if host_proc.poll() is not None and "报告完成-host.json" not in done_roles:
                print(f"[Host] Exited early with code {host_proc.returncode}", flush=True)
                final_outcome = "host_exited_early"
                break

            now = time.monotonic()
            if now - last_report >= 15.0:
                last_report = now
                summary_parts = []
                for r in roles:
                    st = statuses.get(r)
                    if st:
                        summary_parts.append(f"{r}:R{st.get('Round')}/{st.get('Phase')} seq={st.get('Applied')}/{st.get('Validated')} rev={st.get('Revision')}")
                    else:
                        summary_parts.append(f"{r}:waiting(tablet_polled={coord_state.tablet_connected.is_set()})")
                print(f"[{int(now - started_at)}s] " + " | ".join(summary_parts), flush=True)
            time.sleep(1.5)
        else:
            final_outcome = "timeout"

        # Pull remote Player.log and fallback key artifacts from client2 before killing
        if final_outcome == "completed":
            time.sleep(2.0)
        try:
            rpc.sftp.get(remote_log, str(out_dir / "client2" / "Player.log"))
        except Exception as exc:
            print(f"[RemotePC] Warning pulling client2 Player.log: {exc}", flush=True)
        try:
            c2_dir = out_dir / "client2"
            c2_dir.mkdir(parents=True, exist_ok=True)
            for attr in rpc.sftp.listdir_attr(remote_out):
                name = attr.filename
                if not name.endswith((".json", ".jsonl", ".log", ".txt")):
                    continue
                local_path = c2_dir / name
                local_size = local_path.stat().st_size if local_path.exists() else -1
                if attr.st_size is not None and attr.st_size > local_size:
                    rpc.sftp.get(f"{remote_out}/{name}", str(local_path))
        except Exception as exc:
            print(f"[RemotePC] Warning pulling client2 fallback files: {exc}", flush=True)

        if final_outcome == "completed":
            if (out_dir / "首个实例失败.json").exists() or (out_dir / "host" / "net-root" / "首个实例失败.json").exists():
                print("[Coordinator] Found 首个实例失败.json despite completion reports -> marking failed", flush=True)
                final_outcome = "failed"
            else:
                for r in roles:
                    vr_path = out_dir / r / "验证结果.json"
                    if not vr_path.is_file():
                        print(f"[Coordinator] Missing 验证结果.json for {r} -> marking failed", flush=True)
                        final_outcome = "failed"
                        break
                    vr = json.loads(vr_path.read_text(encoding="utf-8-sig"))
                    if not (vr.get("Passed") is True and vr.get("FullGameCompleted") is True):
                        print(f"[Coordinator] {r} 验证结果未通过 (Passed={vr.get('Passed')}, FullGameCompleted={vr.get('FullGameCompleted')}) -> marking failed", flush=True)
                        final_outcome = "failed"
                        break

        summary = {
            "tag": args.tag,
            "outcome": final_outcome,
            "elapsedSeconds": round(time.monotonic() - started_at, 2),
            "tabletPolled": coord_state.tablet_connected.is_set(),
            "ruleMode": args.rule_mode,
            "expansions": args.expansions,
            "botDifficulty": args.bot_difficulty,
            "forcePcEosData": args.force_pc_eos_data,
            "forceRelay": args.force_relay,
        }
        (out_dir / "benchmark_run_summary.json").write_text(json.dumps(summary, indent=2, ensure_ascii=False), encoding="utf-8")
        print("[Benchmark] Summary:", json.dumps(summary, ensure_ascii=False), flush=True)
        if final_outcome != "completed":
            sys.exit(2)
    finally:
        stop_awake.set()
        if host_proc is not None and host_proc.poll() is None:
            try:
                host_proc.wait(timeout=15)
            except subprocess.TimeoutExpired:
                host_proc.terminate()
        if rpc is not None:
            try:
                rpc.run_ps(
                    f"Unregister-ScheduledTask -TaskName {psquote(remote_task_name)} -Confirm:$false -ErrorAction SilentlyContinue;"
                    "Get-Process tuohuang -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue"
                )
            except Exception:
                pass
            rpc.close()
        server.shutdown()
        server.server_close()


if __name__ == "__main__":
    main()
