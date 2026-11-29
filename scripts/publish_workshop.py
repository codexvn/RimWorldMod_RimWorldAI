#!/usr/bin/env python3
"""把工坊简介上传到 Steam 创意工坊。只更新描述，不上传 mod 内容。

用法:
  python scripts/publish_workshop.py                                   # 只检查，不上传（默认）
  python scripts/publish_workshop.py --push --username <Steam用户名>    # 检查通过并输入 yes 确认后上传

  Steam 用户名也可以放在环境变量 STEAMCMD_USER 里。密码和 Steam 令牌不经过本脚本：第一次使用前，在真实的终端里
  运行一次 steamcmd +login <Steam用户名>，按提示输入密码和 Steam 令牌，之后 steamcmd 会复用它自己保存的登录状态。

上传前的检查:
  1. 简介不超过长度上限，并且与当前源码生成的结果一致。不一致时先运行 generate_workshop_description.py
  2. 决定简介内容的文件没有未提交的改动，这样线上描述对应的就是仓库里已提交的内容
  3. 描述与上次确认推送过的相同时不再上传，--force 可以强制上传
  4. 带 --strict 时，三处数据源还必须一致

上传之后:
  脚本读回线上的描述与本地比对，比对一致时把这份描述记入 scripts/publish_state.json。
  读不到或者比对不上时不记录，由你打开页面核对之后再决定是否记录。

VDF 写在系统临时目录里，只有 appid、publishedfileid、description 三个键，上传结束后删除。

与 scripts/workshop_mcp.vdf 的关系:
  那是早期上传整个 mod 时留下的文件，带 contentfolder、previewfile 和 visibility，不带 description。
  本脚本既不读取也不修改它。用那个文件上传 mod 内容不会改动描述，用本脚本更新描述也不会上传 mod 内容。

退出码: 0 表示检查通过（带 --push 时表示已上传并确认），1 表示没有上传（有阻塞项、被取消或 steamcmd 失败），
       2 表示已经调用 steamcmd，但没能确认线上的描述。
"""

import argparse
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
from http.client import HTTPException
from typing import NamedTuple
from urllib.parse import urlencode
from urllib.request import Request, urlopen

sys.dont_write_bytecode = True
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import generate_workshop_description as workshop

ROOT = workshop.ROOT
BBCODE_FILE = workshop.BBCODE_FILE
PUBLISHED_FILE_ID = workshop.PUBLISHED_FILE_ID
MAX_DESCRIPTION_BYTES = workshop.MAX_DESCRIPTION_BYTES

APP_ID = "294100"
WORKSHOP_URL = f"https://steamcommunity.com/sharedfiles/filedetails/?id={PUBLISHED_FILE_ID}"
DETAILS_API = "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/"
STATE_FILE = os.path.join(ROOT, "scripts", "publish_state.json")
STATE_KEY = "rimworld_mcp"
STATE_FIELD = "last_description_sha"
VDF_FILE = os.path.join(tempfile.gettempdir(), "RimWorldMCP_workshop_description.vdf")

# 上传前必须没有未提交改动的路径：生成简介的输入文件，再加上简介文件本身。
# 仓库里其余的未提交改动不影响简介的内容，例如反编译源码子模块的指向，所以不在检查范围内。
GUARDED_PATHS = (*workshop.INPUT_PATHS, workshop.repo_relative(BBCODE_FILE))

STEAMCMD_TIMEOUT_SECONDS = 600
REQUEST_TIMEOUT_SECONDS = 15
POLL_ATTEMPTS = 10
POLL_INTERVAL_SECONDS = 6
MAX_LISTED_PATHS = 12

WHITESPACE_RE = re.compile(r"\s+")
READ_FAILURES = (OSError, ValueError, KeyError, IndexError, RuntimeError, HTTPException)


class Checks(NamedTuple):
    description: str
    digest: str
    up_to_date: bool
    inputs_committed: bool
    already_pushed: bool
    blockers: list
    remarks: list


def ask(prompt):
    """向终端要一个回答；标准输入已经关闭时返回空字符串。"""
    try:
        return input(f"{prompt}：").strip().lower()
    except EOFError:
        return ""


def read_description():
    """读出简介文件并把换行统一成 LF；上传到工坊的就是这份文本。"""
    label = workshop.repo_relative(BBCODE_FILE)
    if not os.path.exists(BBCODE_FILE):
        raise RuntimeError(f"找不到简介文件 {label}，请先运行 python scripts/generate_workshop_description.py")
    try:
        with open(BBCODE_FILE, "r", encoding="utf-8", newline="") as handle:
            return handle.read().replace("\r\n", "\n")
    except (OSError, UnicodeError) as error:
        raise RuntimeError(f"无法读取简介文件 {label}：{error}") from error


def uncommitted_paths(paths=()):
    """返回有未提交改动的路径在 git status 里的原始行；paths 用来限定检查范围。"""
    command = ["git", "-C", ROOT, "status", "--porcelain", "--ignore-submodules=all"]
    try:
        result = subprocess.run(command + (["--", *paths] if paths else []), capture_output=True,
                                text=True, encoding="utf-8", errors="replace", check=False)
    except OSError as error:
        raise RuntimeError(f"无法运行 git：{error}") from error
    if result.returncode != 0:
        raise RuntimeError(f"无法读取 git 工作树的状态：{result.stderr.strip()}")
    return [line.strip() for line in result.stdout.splitlines() if line.strip()]


def escape_vdf(text):
    """VDF 的带引号字符串里，反斜杠和双引号要转义；换行统一成 LF，原样留在引号内。"""
    return text.replace("\r\n", "\n").replace("\r", "\n").replace("\\", "\\\\").replace('"', '\\"')


def write_vdf(description):
    vdf = ('"workshopitem"\n{\n'
           f'  "appid" "{APP_ID}"\n'
           f'  "publishedfileid" "{PUBLISHED_FILE_ID}"\n'
           f'  "description" "{escape_vdf(description)}"\n'
           '}\n')
    with open(VDF_FILE, "wb") as handle:
        handle.write(vdf.encode("utf-8"))


def read_state():
    if not os.path.exists(STATE_FILE):
        return {}, "\n"
    with open(STATE_FILE, "r", encoding="utf-8", newline="") as handle:
        raw = handle.read()
    return json.loads(raw), workshop.newline_of(raw)


def pushed_description_digest():
    return read_state()[0].get(STATE_KEY, {}).get(STATE_FIELD, "")


def format_inline(value):
    if not isinstance(value, dict):
        return json.dumps(value)
    return "{ " + ", ".join(f"{json.dumps(key)}: {json.dumps(item)}" for key, item in value.items()) + " }"


def record_pushed_description(digest):
    """把确认推送过的描述的哈希记入 publish_state.json，沿用文件原有的排版：每个 mod 占一行。"""
    state, newline = read_state()
    state.setdefault(STATE_KEY, {})[STATE_FIELD] = digest
    entries = ",\n".join(f"  {json.dumps(key)}: {format_inline(value)}" for key, value in state.items())
    with open(STATE_FILE, "wb") as handle:
        handle.write(("{\n" + entries + "\n}" + newline).encode("utf-8"))


def fetch_online_item():
    """读取工坊物品的公开信息，读不到时抛出异常。"""
    body = urlencode({"itemcount": 1, "publishedfileids[0]": PUBLISHED_FILE_ID}).encode()
    request = Request(DETAILS_API, data=body, headers={"User-Agent": "RimWorldMCP-workshop-publish"})
    with urlopen(request, timeout=REQUEST_TIMEOUT_SECONDS) as response:
        details = json.load(response)["response"]["publishedfiledetails"]
    if not details or details[0].get("result") != 1:
        raise RuntimeError(f"Steam 接口没有返回物品 {PUBLISHED_FILE_ID} 的信息")
    return details[0]


def compare_descriptions(local, online):
    """返回「相同」「仅空白字符不同」或「不同」。"""
    if local == online.replace("\r\n", "\n"):
        return "相同"
    return "仅空白字符不同" if WHITESPACE_RE.sub("", local) == WHITESPACE_RE.sub("", online) else "不同"


def wait_for_online_description(description, previous):
    """上传后轮询线上的描述，返回 (是否确认, 说明)。previous 是上传前读到的物品信息，读不到时为 None。

    判定以描述内容为准：steamcmd 报告提交成功后，线上描述与本地一致即视为已生效。
    time_updated 不能作判定条件——2026-11-29 的首次真实上传中，提交成功后一分钟内接口返回的
    更新时间仍是旧值，按时间戳判定会误报失败；previous 只用于在说明里指出时间戳是否已刷新。
    """
    failures, verdict, attempts = 0, "", 0
    for attempt in range(POLL_ATTEMPTS):
        attempts = attempt + 1
        if attempt:
            time.sleep(POLL_INTERVAL_SECONDS)
        try:
            item = fetch_online_item()
        except READ_FAILURES as error:
            failures += 1
            verdict = f"读取线上描述失败（{type(error).__name__}: {error}）"
            if failures >= 3:
                break
            continue
        verdict = compare_descriptions(description, item.get("description") or "")
        if verdict != "不同":
            note = "，空白字符与本地略有差别" if verdict != "相同" else ""
            stale = previous is not None and int(item.get("time_updated") or 0) <= int(previous.get("time_updated") or 0)
            if stale:
                note += "；接口的更新时间尚未刷新，以上传后的描述内容为准"
            return True, f"读回的线上描述与本地一致{note}"
        verdict = "读回的线上描述与本地不一致"
    return False, f"{verdict}；一共读取了 {attempts} 次"


def kill_process_tree(process):
    if os.name == "nt":
        subprocess.run(["taskkill", "/PID", str(process.pid), "/T", "/F"], capture_output=True, check=False)
    else:
        process.kill()


def run_steamcmd(steamcmd, username):
    """运行 steamcmd，返回 (退出码, 输出, 是否超时)。标准输入接的是空设备，steamcmd 不能在这里索要密码。"""
    command = [steamcmd, "+login", username, "+workshop_build_item", VDF_FILE, "+quit"]
    print("正在运行：" + " ".join(command))
    process = subprocess.Popen(command, cwd=os.path.dirname(VDF_FILE), stdin=subprocess.DEVNULL,
                               stdout=subprocess.PIPE, stderr=subprocess.STDOUT, encoding="utf-8", errors="replace")
    try:
        output, _ = process.communicate(timeout=STEAMCMD_TIMEOUT_SECONDS)
        return process.returncode, output, False
    except subprocess.TimeoutExpired:
        kill_process_tree(process)
        output, _ = process.communicate()
        return process.returncode, output, True


def inspect(strict):
    """执行上传前的全部检查并生成 VDF，但不运行 steamcmd。blockers 非空时不能上传。"""
    blockers, remarks = [], []
    description = read_description()
    size = len(description.encode("utf-8"))
    if not description.strip():
        blockers.append("简介文件是空的")
    if size > MAX_DESCRIPTION_BYTES:
        blockers.append(f"简介有 {size} 字节，超过上限 {MAX_DESCRIPTION_BYTES} 字节；请精简模板后重新生成")

    up_to_date = False
    try:
        generation = workshop.generate()
    except workshop.GenerateError as error:
        blockers.append(f"简介无法由当前源码重新生成：{error}")
    else:
        up_to_date = generation.bbcode == description
        if not up_to_date:
            blockers.append("简介文件与当前源码生成的结果不一致，请先运行 python scripts/generate_workshop_description.py")
        lines = workshop.describe_issues(generation.issues)
        if lines and strict:
            blockers.append("三处数据源不一致（--strict）：\n    " + "\n    ".join(lines))
        else:
            remarks += lines

    dirty = uncommitted_paths(GUARDED_PATHS)
    if dirty:
        listed = dirty[:MAX_LISTED_PATHS]
        if len(dirty) > MAX_LISTED_PATHS:
            listed.append(f"……一共 {len(dirty)} 个，其余的用 git status 查看")
        blockers.append("决定简介内容的文件有未提交的改动，请先提交它们：\n    " + "\n    ".join(listed))
    others = max(len(uncommitted_paths()) - len(dirty), 0)
    if others:
        remarks.append(f"工作树里另有 {others} 处与简介内容无关的未提交改动，它们不影响这次上传")

    write_vdf(description)
    digest = hashlib.sha256(description.encode("utf-8")).hexdigest()
    return Checks(description, digest, up_to_date, not dirty, digest == pushed_description_digest(), blockers, remarks)


def report(checks, push, steamcmd, blockers):
    size = len(checks.description.encode("utf-8"))
    print(f"简介：{workshop.repo_relative(BBCODE_FILE)}，{len(checks.description)} 个字符，{size} 字节（上限 {MAX_DESCRIPTION_BYTES} 字节）")
    print(f"简介与当前源码生成的结果一致：{'是' if checks.up_to_date else '否'}")
    print(f"决定简介内容的文件没有未提交的改动：{'是' if checks.inputs_committed else '否'}")
    print(f"描述与上次确认推送的相同：{'是' if checks.already_pushed else '否'}")
    print(f"VDF 已生成：{VDF_FILE}，只有 appid、publishedfileid、description 三个键")
    print(f"steamcmd：{steamcmd or '在 PATH 里没有找到'}")
    for line in checks.remarks:
        print(f"[提醒] {line}")
    for line in blockers:
        print(f"[阻塞] {line}")
    if not push:
        print("\n本次只检查，没有调用 steamcmd。")
        if not blockers:
            print("上传的命令：python scripts/publish_workshop.py --push --username <Steam用户名>")


def push(checks, username, steamcmd, force):
    if checks.already_pushed and not force:
        print("\n这份描述与上次确认推送的相同，没有上传。确实需要重新上传时加上 --force。")
        return 0

    online = None
    try:
        online = fetch_online_item()
    except READ_FAILURES as error:
        print(f"\n上传之前读不到线上的描述（{type(error).__name__}: {error}），这次不做线上比对。")
    if online is not None and compare_descriptions(checks.description, online.get("description") or "") != "不同":
        print("\n线上的描述已经是本地这一份，无需上传。")
        record_pushed_description(checks.digest)
        return 0

    print("\n即将执行的操作：用 steamcmd 更新工坊物品的描述。标题、预览图和 mod 内容都不会改动。")
    print(f"上传不能撤销，结果需要到 {WORKSHOP_URL} 核对。")
    print("steamcmd 登录这个账号可能使桌面客户端的登录状态失效，上传应在关闭游戏之后进行。")
    if ask("输入 yes 确认上传") != "yes":
        print("已取消，没有上传。")
        return 1

    write_vdf(checks.description)
    try:
        returncode, output, timed_out = run_steamcmd(steamcmd, username)
    finally:
        os.remove(VDF_FILE)
    if timed_out:
        print(f"steamcmd 超过 {STEAMCMD_TIMEOUT_SECONDS} 秒没有结束，已经终止它。")
    print(f"steamcmd 已经结束，退出码是 {returncode}。输出的末尾是：")
    for line in [line for line in output.splitlines() if line.strip()][-15:]:
        print(f"    {line}")

    confirmed, detail = wait_for_online_description(checks.description, online)
    if confirmed:
        record_pushed_description(checks.digest)
        print(f"\n上传完成：{detail}。")
        return 0
    print(f"\n没能确认线上的描述已经更新：{detail}。请打开 {WORKSHOP_URL} 核对。")
    if ask("如果页面上的描述已经是本地这一份，输入 yes 把它记为已推送") == "yes":
        record_pushed_description(checks.digest)
        return 0
    print("没有记录这次上传，下次运行时还会提示上传。")
    return 2


def main():
    # 输出被重定向时，中文 Windows 上的 Python 默认按 GBK 输出，遇到 GBK 以外的字符还会让打印本身出错；统一成 UTF-8
    for stream in (sys.stdout, sys.stderr):
        stream.reconfigure(encoding="utf-8", errors="backslashreplace")

    parser = argparse.ArgumentParser(description="把工坊简介上传到 Steam 创意工坊，只更新描述")
    parser.add_argument("--push", action="store_true", help="真正上传；不带这个参数时只检查")
    parser.add_argument("--username", metavar="NAME", help="Steam 用户名，也可以用环境变量 STEAMCMD_USER 提供")
    parser.add_argument("--force", action="store_true", help="描述与上次确认推送过的相同时照样上传")
    parser.add_argument("--strict", action="store_true", help="三处数据源不一致时拒绝上传")
    args = parser.parse_args()

    try:
        checks = inspect(args.strict)
        steamcmd = shutil.which("steamcmd")
        username = (args.username or os.environ.get("STEAMCMD_USER", "")).strip()
        blockers = list(checks.blockers)
        if args.push:
            if not steamcmd:
                blockers.append("在 PATH 里找不到 steamcmd")
            if not username:
                blockers.append("没有提供 Steam 用户名；用 --username 给出，或者设置环境变量 STEAMCMD_USER")
            elif any(character.isspace() for character in username):
                blockers.append("Steam 用户名里有空白字符")
        report(checks, args.push, steamcmd, blockers)
        if not args.push:
            return 1 if blockers else 0
        if blockers:
            print("\n有阻塞项，没有上传。")
            return 1
        return push(checks, username, steamcmd, args.force)
    except (*READ_FAILURES, workshop.GenerateError) as error:
        print(f"错误：{error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
