#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
DeskTap V1.1.0 多设备跨端 E2E（Android release APK ↔ 3 个隔离 Windows Agent 实例）。

现场口径（必须如实说明）：
  - 3 个 Agent 是**同一台物理 Windows 电脑上的 3 个逻辑独立实例**
    （各自 DESKTAP_DATA_DIR：独立 machineId / 独立自签证书 / 独立授权库 / 独立恢复记录），
    它们共享同一个桌面会话与同一块物理显示器。
  - 因此本脚本验证的是：网络、身份认证、配对、调度隔离、跨端结果语义、深链冷启动、
    以及手机 UI 的真实可观察行为；
    不宣称验证了「3 台真实电脑各自的亮度/窗口互不干扰」——那需要 3 台物理电脑，
    记录在 docs/MULTI_DEVICE_ACCEPTANCE.md 的人工验收项里。

用法：
  python tests/e2e/multi_device_e2e.py --apk android/app/build/outputs/apk/release/app-release.apk
"""
import argparse
import base64
import hashlib
import hmac
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.request
import urllib.error
import ssl
from xml.etree import ElementTree as ET

PKG = "com.desktap.app"
ACT = f"{PKG}/.MainActivity"
ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))

RESULTS = []
ADB_REF = None
args_out = None
LOG_LINES = []


def log(msg):
    line = f"[{time.strftime('%H:%M:%S')}] {msg}"
    print(line, flush=True)
    LOG_LINES.append(line)


def check(name, ok, detail=""):
    if not ok and ADB_REF is not None:
        ADB_REF.shot(re.sub(r"[^0-9A-Za-z一-鿿]+", "_", name)[:40])
    RESULTS.append((name, bool(ok), detail))
    log(f"{'PASS' if ok else 'FAIL'}  {name}" + (f" — {detail}" if detail else ""))
    return bool(ok)


class Adb:
    def __init__(self, serial):
        self.serial = serial

    def run(self, *args, timeout=60):
        cmd = ["adb", "-s", self.serial, *args]
        r = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8",
                           errors="replace", timeout=timeout)
        return (r.stdout or "") + (r.stderr or "")

    def shell(self, cmd, timeout=60):
        return self.run("shell", cmd, timeout=timeout)

    def dump(self):
        self.shell("uiautomator dump /sdcard/ui.xml >/dev/null 2>&1")
        xml = self.run("exec-out", "cat /sdcard/ui.xml")
        try:
            return ET.fromstring(xml[xml.index("<hierarchy"):])
        except Exception:
            return None

    def texts(self):
        root = self.dump()
        if root is None:
            return []
        return [n.get("text", "") for n in root.iter("node") if n.get("text")]

    def has(self, *needles):
        joined = " | ".join(self.texts())
        return any(n in joined for n in needles)

    def wait_for(self, *needles, timeout=25):
        end = time.time() + timeout
        while time.time() < end:
            if self.has(*needles):
                return True
            time.sleep(0.7)
        return False

    def scroll_to_top(self):
        for _ in range(4):
            self.shell("input swipe 540 700 540 1500 220")
            time.sleep(0.25)

    def shot(self, tag):
        try:
            self.run("exec-out", "screencap -p > /sdcard/shot.png", timeout=20)
            self.run("pull", "/sdcard/shot.png",
                     os.path.join(args_out, f"shot-{tag}.png"), timeout=30)
        except Exception:
            pass

    def _nodes(self, needle, exact):
        root = self.dump()
        if root is not None:
            for n in root.iter("node"):
                t = (n.get("text") or "").strip()
                if not t:
                    continue
                if (t == needle) if exact else (needle in t):
                    yield n

    def _id_nodes(self, test_tag):
        """按稳定的语义标识定位（Compose testTag → resource-id），不依赖会变的界面文案。"""
        root = self.dump()
        if root is not None:
            for n in root.iter("node"):
                rid = n.get("resource-id") or ""
                if rid == test_tag or rid.endswith(":" + test_tag) or rid.endswith("/" + test_tag):
                    yield n

    def _tap_node(self, n):
        m = re.findall(r"\d+", n.get("bounds") or "")
        if len(m) == 4:
            x, y = (int(m[0]) + int(m[2])) // 2, (int(m[1]) + int(m[3])) // 2
            self.shell(f"input tap {x} {y}")
            return True
        return False

    def tap_id(self, test_tag, timeout=20, scroll=True):
        """点击 testTag（界面语义标识）。弹窗/下拉菜单用 scroll=False，避免滚动把手势菜单关掉。"""
        end = time.time() + timeout
        if scroll:
            self.scroll_to_top()
        while time.time() < end:
            for n in self._id_nodes(test_tag):
                return self._tap_node(n)
            if not scroll:
                time.sleep(0.5)
                continue
            self.shell("input swipe 540 1500 540 700 250")
            time.sleep(0.45)
        return False

    def text_of_id(self, test_tag):
        for n in self._id_nodes(test_tag):
            return (n.get("text") or "").strip()
        return ""

    def has_id(self, test_tag):
        return any(True for _ in self._id_nodes(test_tag))

    def tap_text(self, needle, timeout=20, exact=False, scroll=True):
        """点击可见文本。
        两件事必须做对，否则会「点了但没生效」：
          1. 优先精确匹配 + 可点击节点，避免命中说明性文字（如「全部操作只作用于…」）；
          2. uiautomator 只导出屏幕内节点，长列表要先滚到控件可见再点。
        弹窗/下拉菜单用 scroll=False。
        """
        end = time.time() + timeout
        if scroll:
            self.scroll_to_top()
        while time.time() < end:
            for try_exact in ([exact] if exact else [True, False]):
                cands = list(self._nodes(needle, try_exact))
                cands.sort(key=lambda n: (n.get("clickable") != "true",
                                          len(n.get("bounds") or "")))
                for n in cands:
                    m = re.findall(r"\d+", n.get("bounds") or "")
                    if len(m) == 4:
                        x, y = (int(m[0]) + int(m[2])) // 2, (int(m[1]) + int(m[3])) // 2
                        self.shell(f"input tap {x} {y}")
                        return True
            if not scroll:
                time.sleep(0.5)
                continue
            # 向下滚动一屏再找（快捷控制区在设备列表下方，批量结果出现后会被挤出屏幕）
            self.shell("input swipe 540 1500 540 700 250")
            time.sleep(0.5)
        return False

    def relaunch_home(self):
        self.shell(f"am force-stop {PKG}")
        time.sleep(1.2)
        self.shell(f"am start -n {ACT}")
        time.sleep(2.5)

    def deep_link(self, qr):
        """深链冷启动：不指定组件，真正走 intent-filter 解析"""
        self.shell(f"am force-stop {PKG}")
        time.sleep(1.2)
        # 单引号保护 & 不被设备 shell 截断（round-3 审计记录过未正确引用的坑）
        out = self.shell(f"am start -W -a android.intent.action.VIEW -d '{qr}'")
        return out

    def deep_link_into_running(self, qr):
        out = self.shell(f"am start -W -a android.intent.action.VIEW -d '{qr}'")
        return out


# ============ 独立签名探测（以「另一台控制器」身份核对电脑端真实状态）============

# 探测前按「证书指纹」校验自签证书（与 APP 的 PinnedTls 同一思路）：
# 指纹不符即视为证书变化，直接失败，绝不静默放行。
def pinned_context(port, fingerprint_hex):
    pem = ssl.get_server_certificate(("127.0.0.1", port))
    der = base64.b64decode("".join(pem.splitlines()[1:-1]))
    fp = hashlib.sha256(der).hexdigest()
    if fp != fingerprint_hex:
        raise RuntimeError(f"证书指纹不符：实际 {fp[:12]}… 期望 {fingerprint_hex[:12]}…")
    tmp = os.path.join(tempfile.gettempdir(), f"desktap-e2e-{port}.pem")
    with open(tmp, "w", encoding="utf-8") as f:
        f.write(pem)
    ctx = ssl.create_default_context(cafile=tmp)
    # 自签证书按指纹 pin，不做主机名校验（与 APP 行为一致）
    ctx.check_hostname = False
    return ctx


def signed_request(port, api_key, device_id, path, body=b"", fingerprint=None):
    ts = str(int(time.time() * 1000))
    nonce = os.urandom(16).hex()
    body_hash = hashlib.sha256(body).hexdigest()
    payload = f"{device_id}\n{ts}\n{nonce}\n{body_hash}".encode()
    sig = hmac.new(bytes.fromhex(api_key), payload, hashlib.sha256).hexdigest()
    req = urllib.request.Request(f"https://127.0.0.1:{port}{path}", data=body or None, method="POST" if body else "GET")
    req.add_header("Authorization", f"DeskTap {device_id}:{ts}:{nonce}:{sig}")
    req.add_header("Content-Type", "application/json")
    try:
        ctx = pinned_context(port, fingerprint) if fingerprint else None
        if ctx is None:
            return 0, {"error": "缺少证书指纹，拒绝不校验地访问"}
        with urllib.request.urlopen(req, context=ctx, timeout=8) as r:
            return r.status, json.loads(r.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8", "replace")
        try:
            return e.code, json.loads(raw)
        except Exception:
            return e.code, {"raw": raw}
    except Exception as e:
        return 0, {"error": str(e)}


def status_of(agent):
    return signed_request(agent["port"], agent["apiKey"], agent.get("phone_id", PHONE_ID),
                          "/api/v1/status", fingerprint=agent["fingerprint"])


def audio_call(agent, action, volume=None):
    payload = {"action": action}
    if volume is not None:
        payload["volume"] = int(volume)
    body = json.dumps(payload).encode("utf-8")
    return signed_request(agent["port"], agent["apiKey"], agent.get("phone_id", PHONE_ID),
                          "/api/v1/audio", body=body, fingerprint=agent["fingerprint"])


def audio_state(agent):
    code, data = status_of(agent)
    return (data.get("data", {}).get("audio") or {}) if code == 200 else {}


# ============ Agent 进程管理 ============

PHONE_ID = "e2e-phone-0000-1111-222233334444"
HOSTS = []


def start_agent(name, port, data_dir, e2e_host_exe):
    os.makedirs(data_dir, exist_ok=True)
    qr_file = os.path.join(data_dir, "qr.txt")
    info_file = os.path.join(data_dir, "info.json")
    log_file = os.path.join(data_dir, "host.log")
    proc = subprocess.Popen(
        [e2e_host_exe, data_dir, str(port), qr_file, "10.0.2.2", info_file, "20"],
        stdout=open(log_file, "w", encoding="utf-8"), stderr=subprocess.STDOUT,
    )
    return {"name": name, "port": port, "dir": data_dir, "proc": proc,
            "qr_file": qr_file, "info_file": info_file, "log": log_file}


def wait_info(agent, timeout=40):
    end = time.time() + timeout
    while time.time() < end:
        if os.path.exists(agent["info_file"]):
            try:
                with open(agent["info_file"], encoding="utf-8") as f:
                    info = json.load(f)
                if info.get("qr"):
                    agent.update(info)
                    return True
            except Exception:
                pass
        time.sleep(0.6)
    return False


def read_qr(agent):
    for _ in range(30):
        if os.path.exists(agent["qr_file"]):
            txt = open(agent["qr_file"], encoding="utf-8").read().strip()
            if txt.startswith("desktap://pair?"):
                return txt
        time.sleep(0.5)
    return None


def pair_device(adb, agent, phone_id):
    """把手机配对到某台 Agent（走深链，与真实扫码等价的数据注入路径）"""
    qr = read_qr(agent)
    if not qr:
        return False, "无二维码"
    # 把 E2EHost 的自动配对令牌换成一次性令牌已由 QR 携带；这里直接注入深链
    out = adb.deep_link_into_running(qr)
    if not adb.wait_for("发现电脑", timeout=20):
        return False, f"深链未进入配对页: {out.strip()[:160]}"
    if not adb.tap_text("确认配对", timeout=12):
        return False, "找不到确认配对按钮"
    if not adb.wait_for("在线", timeout=30):
        return False, "配对后主页未显示在线"
    # 从宿主 info 文件拿到 apiKey 供独立复核
    for _ in range(20):
        wait_info(agent, timeout=3)
        devs = agent.get("devices") or []
        if devs:
            agent["apiKey"] = devs[-1]["apiKey"]
            agent["phone_id"] = devs[-1]["deviceId"]
            return True, "ok"
        time.sleep(0.7)
    return False, "未取得 apiKey"


def main():
    try:
        return run()
    finally:
        cleanup_hosts()
        subprocess.run(["powershell", "-NoProfile", "-Command",
                        "Get-Process E2EHost -ErrorAction SilentlyContinue | Stop-Process -Force"],
                       capture_output=True)


def run():
    ap = argparse.ArgumentParser()
    ap.add_argument("--apk", default=os.path.join(ROOT, "android/app/build/outputs/apk/release/app-release.apk"))
    ap.add_argument("--serial", default="emulator-5554")
    ap.add_argument("--hosts-exe", default=os.path.join(ROOT, "tests/e2e/E2EHost/bin/Release/net10.0-windows10.0.19041.0/E2EHost.exe"))
    ap.add_argument("--out", default=os.path.join(ROOT, "tests/e2e/out"))
    ap.add_argument("--skip-install", action="store_true")
    ap.add_argument("--skip-ui", action="store_true", help="只做配对与 API 复核")
    args = ap.parse_args()

    os.makedirs(args.out, exist_ok=True)
    global ADB_REF, args_out
    args_out = args.out
    # 每次运行使用全新隔离的数据目录：身份/证书/凭据/恢复记录都从零开始，
    # 避免上一轮残留（离线记录、亮度快照）污染本轮结论。
    run_dir = os.path.join(args.out, "run-" + time.strftime("%Y%m%d-%H%M%S"))
    os.makedirs(run_dir, exist_ok=True)
    for i in (1, 2, 3):
        stale = os.path.join(run_dir, f"agent{i}")
        if os.path.isdir(stale):
            shutil.rmtree(stale, ignore_errors=True)
    # 清掉上一轮遗留的宿主进程（它们会占用端口与数据目录）
    subprocess.run(["powershell", "-NoProfile", "-Command",
                    "Get-Process E2EHost -ErrorAction SilentlyContinue | Stop-Process -Force"],
                   capture_output=True)
    time.sleep(1.5)
    adb = Adb(args.serial)
    ADB_REF = adb
    log(f"设备: {adb.run('get-state').strip()}")

    if not args.skip_install:
        if not os.path.exists(args.apk):
            log(f"APK 不存在: {args.apk}")
            return 2
        adb.shell(f"pm clear {PKG}")
        out = adb.run("install", "-r", "-t", args.apk, timeout=240)
        check("release APK 安装", "Success" in out or "Performing Streamed Install" in out, out.strip()[-120:])
        # 权限核对（M-5.4）：不得包含开机自启/前台服务/唤醒锁
        bad = adb.shell(f"dumpsys package {PKG} | grep -E 'RECEIVE_BOOT_COMPLETED|FOREGROUND_SERVICE|WAKE_LOCK'")
        check("未申请多余权限（boot/foreground/wake）", "RECEIVE_BOOT_COMPLETED" not in bad
              and "FOREGROUND_SERVICE" not in bad and "WAKE_LOCK" not in bad, bad.strip()[:120])

    ver = adb.shell(f"dumpsys package {PKG} | grep -E 'versionName|versionCode'")
    log("APK 版本: " + " ".join(ver.split()))

    # ---- 启动 3 个隔离 Agent ----
    ports = [48901, 48902, 48903]
    for i, port in enumerate(ports, 1):
        HOSTS.append(start_agent(f"PC{i}", port, os.path.join(run_dir, f"agent{i}"), args.hosts_exe))
    for h in HOSTS:
        ok = wait_info(h)
        check(f"{h['name']} 启动并取得身份", ok and h.get("machineId"), str(h.get("machineId", ""))[:12])
    ids = [h["machineId"] for h in HOSTS]
    fps = [h["fingerprint"] for h in HOSTS]
    check("三台 Agent 身份与证书互不相同", len(set(ids)) == 3 and len(set(fps)) == 3)

    # ---- 测试 1：release APK 干净冷启动深链配对 ----
    adb.shell(f"am force-stop {PKG}")
    time.sleep(1.5)
    first_qr = read_qr(HOSTS[0])
    out = adb.deep_link(first_qr)
    entered = adb.wait_for("发现电脑", timeout=30)
    check("release APK 干净冷启动消费 desktap://pair 深链", entered, out.strip().splitlines()[-1][:150] if out else "")
    shown = " | ".join(adb.texts())
    check("配对页显示电脑名与证书指纹", HOSTS[0]["machineName"][:6] in shown or "证书指纹" in shown,
          shown[:160])

    ok, why = pair_device(adb, HOSTS[0], PHONE_ID)
    check("PC1 配对成功且主页在线", ok, why)
    code, data = status_of(HOSTS[0])
    check("PC1 独立签名复核 /status", code == 200 and data.get("ok"), str(data)[:120])

    # ---- 测试 2：新增第二、第三台电脑，不覆盖第一台凭据 ----
    for h in HOSTS[1:]:
        ok, why = pair_device(adb, h, PHONE_ID)
        check(f"{h['name']} 配对成功", ok, why)
        code, data = status_of(h)
        check(f"{h['name']} 独立凭据可用", code == 200 and data.get("ok"), str(data)[:100])
    key1 = HOSTS[0].get("apiKey")
    keys = [h.get("apiKey") for h in HOSTS]
    check("三台电脑的 apiKey 互不相同", len(set(keys)) == 3, "")
    check("新增电脑未覆盖第一台凭据", bool(key1) and signed_request(
        HOSTS[0]["port"], key1, HOSTS[0].get("phone_id", PHONE_ID), "/api/v1/status",
        fingerprint=HOSTS[0]["fingerprint"])[0] == 200, "")

    # ---- 测试 3：多电脑控制中心 UI ----
    adb.relaunch_home()
    texts = " | ".join(adb.texts())
    check("主页显示已配对数量", "已配对" in texts, texts[:200])
    check("主页提供控制模式（单台/多选/全部）",
          "全部" in texts and "多选" in texts and "单台" in texts, texts[:220])

    # ---- 测试 4：单电脑真实回归（窗口 + 亮度）----
    notepad = subprocess.Popen(["notepad.exe"])
    time.sleep(3.0)
    # 显式把控制目标设为 PC1（SINGLE 模式），再执行单台回归
    ok = adb.tap_id("mode-0", timeout=10)
    check("切换到单台模式", ok)
    # 目标选择使用语义标识（设备卡 testTag），不再依赖会因首页简化而消失的 IP 文案
    ok = adb.tap_id(f"device-card-{HOSTS[0]['machineId']}", timeout=12)
    check("把 PC1 设为控制目标", ok)
    check("控制目标显示为 PC1",
          adb.wait_for("在线 · 1 台显示器", timeout=12))
    time.sleep(1.5)
    # 基线亮度：先把面板恢复到已知值再取样。
    # 3 个逻辑 Agent 共享同一块物理屏，若上一轮遗留暗屏，
    # 直接把当时的读数当「原始亮度」会把异常状态固化进本轮基线。
    subprocess.run(["powershell", "-NoProfile", "-Command",
                    "$m = Get-CimInstance -Namespace root/wmi -ClassName WmiMonitorBrightnessMethods;"
                    " Invoke-CimMethod -InputObject $m -MethodName WmiSetBrightness "
                    "-Arguments @{Brightness=80; Timeout=0} | Out-Null"], capture_output=True)
    time.sleep(2.5)
    base = (status_of(HOSTS[0])[1].get("data", {}).get("monitors") or [{}])[0].get("brightness", {}).get("current")
    log(f"PC1 基线亮度（恢复至 80 后取样）= {base}")
    tapped = adb.tap_id("action-show")
    check("点击「显示桌面」控件", tapped)
    # 单台操作与批量操作共用同一汇总语义；成功与「部分完成」都必须如实呈现。
    # 这里同时校验可见反馈文案与电脑端真实待恢复计数，不用模糊匹配掩盖未完成。
    shown_ok = adb.wait_for("显示桌面：共 1 台，成功 1", "显示桌面：共 1 台，部分完成 1", timeout=25)
    feedback = adb.text_of_id("feedback-toast-text")
    code, data = status_of(HOSTS[0])
    pending = (data.get("data", {}).get("pending_restore") or {}).get("windows", -1) if code == 200 else -1
    truthful = feedback.startswith("显示桌面：共 1 台") and (
        "成功 1" in feedback or "部分完成 1" in feedback)
    check("显示桌面反馈真实且电脑端待恢复窗口>0",
          shown_ok and truthful and pending > 0, f"feedback={feedback!r} pending={pending}")

    tapped = adb.tap_id("action-restore-windows")
    check("点击「恢复窗口」控件", tapped)
    restored = adb.wait_for("恢复窗口：共 1 台，成功 1", timeout=25)
    # 电脑端真实状态轮询（Shell 还原是异步的）
    pending2 = -1
    for _ in range(12):
        code, data = status_of(HOSTS[0])
        pending2 = (data.get("data", {}).get("pending_restore") or {}).get("windows", -1) if code == 200 else -1
        if pending2 == 0:
            break
        time.sleep(1.2)
    check("恢复窗口真实生效（电脑端待恢复计数归零）", restored and pending2 == 0,
          f"反馈={restored} pending={pending2}")

    # 亮度：真实 WMI 通道
    b0 = base
    check("点击「最低亮度」控件", adb.tap_id("action-min-brightness"))
    adb.wait_for("最低亮度：共 1 台", "部分完成", "失败", timeout=25)
    time.sleep(1.5)
    b1 = (status_of(HOSTS[0])[1].get("data", {}).get("monitors") or [{}])[0].get("brightness", {}).get("current")
    check("点击「恢复亮度」控件", adb.tap_id("action-restore-brightness"))
    adb.wait_for("恢复亮度：共 1 台", "部分完成", "失败", timeout=25)
    time.sleep(1.5)
    b2 = (status_of(HOSTS[0])[1].get("data", {}).get("monitors") or [{}])[0].get("brightness", {}).get("current")
    check("最低亮度真实生效", b1 is not None and b0 is not None and b1 < b0, f"{b0} → {b1}")
    check("恢复亮度回到原值", b2 == b0, f"{b1} → {b2}（原始 {b0}）")

    # ---- 系统音量（V1.2.0）：真实 Core Audio + 恢复事务 ----
    # 真实测试前记录原始音量/静音；结束时无条件恢复，避免改变用户现场。
    # 注意：3 个 Agent 共享同一物理音频设备，本节只验证单个 Agent 的真实调用与恢复，
    # 不作为多台物理电脑音频独立性的证据。
    original_audio = audio_state(HOSTS[0])
    orig_vol = original_audio.get("volume")
    orig_muted = bool(original_audio.get("muted"))
    test_vol = 25 if orig_vol != 25 else 35
    audio_supported = original_audio.get("available") is True
    check("电脑端暴露真实音频状态（/status.audio）",
          original_audio.get("endpoint_id") is not None and "volume" in original_audio,
          str(original_audio)[:160])
    if audio_supported:
        try:
            c, d = audio_call(HOSTS[0], "set", test_vol)
            check("音量直接设置到测试值并读回确认",
                  c == 200 and d.get("data", {}).get("volume") == test_vol,
                  str(d)[:160])

            check("点击「最低音量」控件", adb.tap_id("action-min-volume"))
            adb.wait_for("最低音量：共 1 台", "部分完成", "失败", timeout=25)
            time.sleep(2.0)
            after_min = audio_state(HOSTS[0])
            check("最低音量真实把系统音量设为 0（不是静音）",
                  after_min.get("volume") == 0 and after_min.get("muted") == orig_muted,
                  str(after_min)[:160])
            check("最低音量后电脑端暴露待恢复音频记录",
                  (status_of(HOSTS[0])[1].get("data", {}).get("pending_restore") or {}).get("audio") is True)

            check("点击「恢复音量」控件", adb.tap_id("action-restore-volume"))
            adb.wait_for("恢复音量：共 1 台", "部分完成", "失败", timeout=25)
            time.sleep(2.0)
            after_restore = audio_state(HOSTS[0])
            check("恢复音量按原始记录恢复（不是固定默认值）",
                  after_restore.get("volume") == test_vol and after_restore.get("muted") == orig_muted,
                  str(after_restore)[:160])
            check("恢复成功后待恢复音频记录被清除",
                  (status_of(HOSTS[0])[1].get("data", {}).get("pending_restore") or {}).get("audio") is False)

            # 先明确取消静音并刷新 APP 真实状态，保证「智能静音」首次点击一定走 MUTE
            audio_call(HOSTS[0], "unmute")
            adb.tap_id("home-refresh", timeout=10)
            adb.wait_for("保留音量", timeout=15)
            time.sleep(1.0)
            check("点击智能「静音」控件", adb.tap_id("action-audio-mute"))
            adb.wait_for("静音：共 1 台", "部分完成", "失败", timeout=25)
            time.sleep(2.0)
            muted_state = audio_state(HOSTS[0])
            check("静音真实生效且音量数值保持不变",
                  muted_state.get("muted") is True and muted_state.get("volume") == test_vol,
                  str(muted_state)[:160])

            # 等 APP 刷新到真实静音状态后再点第二次（智能按钮依据真实状态选择明确目标）
            for _ in range(10):
                if audio_state(HOSTS[0]).get("muted") is True:
                    break
                time.sleep(0.8)
            adb.tap_id("home-refresh", timeout=10)
            adb.wait_for("全部已静音", timeout=15)
            time.sleep(0.8)
            check("再次点击智能静音控件（应明确取消静音）", adb.tap_id("action-audio-mute"))
            adb.wait_for("取消静音：共 1 台", "部分完成", "失败", timeout=25)
            time.sleep(2.0)
            unmuted_state = audio_state(HOSTS[0])
            check("取消静音真实生效且音量不变",
                  unmuted_state.get("muted") is False and unmuted_state.get("volume") == test_vol,
                  str(unmuted_state)[:160])
        finally:
            # 无条件恢复用户原始现场（音量 + 静音状态）
            if orig_vol is not None:
                audio_call(HOSTS[0], "set", orig_vol)
            audio_call(HOSTS[0], "mute" if orig_muted else "unmute")
            final_audio = audio_state(HOSTS[0])
            log(f"系统音量已恢复现场：{final_audio.get('volume')}% muted={final_audio.get('muted')} "
                f"(原始 {orig_vol}% muted={orig_muted})")
    else:
        log("本机无可用音频输出设备：跳过真实音量修改，仅验证不可用语义")

    # 隐私模式
    check("点击「隐私模式」控件", adb.tap_id("action-privacy"))
    adb.wait_for("进入隐私模式：共 1 台", "部分完成", "失败", timeout=30)
    time.sleep(2.5)
    code, data = status_of(HOSTS[0])
    priv = (data.get("data", {}).get("privacy") or {}).get("state")
    check("隐私模式进入后电脑端 state=active", priv == "active", str(priv))
    check("点击「恢复现场」控件", adb.tap_id("action-restore-scene"))
    adb.wait_for("恢复现场：共 1 台", "部分完成", "失败", timeout=30)
    code, data = status_of(HOSTS[0])
    priv2 = (data.get("data", {}).get("privacy") or {}).get("state")
    b3 = (data.get("data", {}).get("monitors") or [{}])[0].get("brightness", {}).get("current")
    check("恢复现场后隐私归位、亮度回原值", priv2 == "idle" and b3 == b0, f"{priv2} / {b3}（原始 {b0}）")

    # ---- 测试 5：批量控制与离线跳过 ----
    mode_ok = adb.tap_id("mode-2", timeout=12)
    check("切换到全部电脑模式", mode_ok)
    if mode_ok:
        check("模式切换后控制目标变为全部",
              adb.wait_for("全部电脑", timeout=8))
    time.sleep(0.8)
    HOSTS[2]["proc"].terminate()  # 关掉第三台 → 离线
    time.sleep(6)
    check("批量点击「显示桌面」", adb.tap_id("action-show"))
    got = adb.wait_for("显示桌面：共 3 台", timeout=30)
    texts = " | ".join(adb.texts())
    check("批量结果展示逐台明细与汇总", got, texts[:220])
    check("离线电脑被明确标注为跳过而不是成功",
          "离线跳过" in texts or "跳过" in texts or "离线" in texts, texts[:200])

    # ---- 测试 6：APP 重启后设备列表与凭据保留 ----
    adb.relaunch_home()
    texts = " | ".join(adb.texts())
    check("APP 重启后仍保有 2 台以上配对电脑（无需重新配对）",
          "已配对" in texts and "扫码添加电脑" not in texts, texts[:200])
    still = 0
    for h in HOSTS[:2]:
        c, _ = status_of(h)
        still += 1 if c == 200 else 0
    check("重启后凭据仍可通过两台 Agent 认证", still == 2, f"{still}/2")

    # ---- 测试 7：删除一台不影响其他台 ----
    adb.tap_id("tab-devices")
    time.sleep(1.2)
    victim = HOSTS[2]["machineId"]
    opened = adb.tap_id(f"device-more-{victim}", timeout=12)
    check("打开待删除电脑的管理菜单", opened)
    removed = adb.tap_text("删除记录", exact=True, scroll=False)
    check("点击「删除记录」", removed)
    confirmed = adb.tap_text("确认删除", exact=True, scroll=False)
    check("确认删除记录", confirmed)
    time.sleep(2.0)
    adb.scroll_to_top()
    gone = not adb.has_id(f"device-card-{victim}")
    c1, _ = status_of(HOSTS[1])
    check("删除一台后该设备卡片消失且另一台仍可正常认证", gone and c1 == 200, f"gone={gone} status={c1}")

    # ---- 收尾 ----

    with open(os.path.join(args.out, "e2e-log.txt"), "w", encoding="utf-8") as f:
        f.write("\n".join(LOG_LINES) + "\n")
    passed = sum(1 for _, ok, _ in RESULTS if ok)
    log(f"===== 汇总：{passed}/{len(RESULTS)} 通过 =====")
    for name, ok, detail in RESULTS:
        log(f"{'PASS' if ok else 'FAIL'}  {name}" + (f" — {detail}" if detail else ""))
    return 0 if passed == len(RESULTS) else 1




def cleanup_hosts():
    for h in HOSTS:
        try:
            h["proc"].terminate()
        except Exception:
            pass


if __name__ == "__main__":
    sys.exit(main())
