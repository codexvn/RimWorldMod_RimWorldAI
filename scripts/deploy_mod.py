#!/usr/bin/env python3
"""把构建暂存目录部署到游戏 Mods 链接指向的正式目录。

用法:
  python scripts/deploy_mod.py           # 部署 + 清理
  python scripts/deploy_mod.py --check   # 只看状态不改动

要点:
  - 游戏运行中会锁定已加载的 DLL；.NET 运行时加载程序集带 FILE_SHARE_DELETE，
    被锁文件可改名挪走（进程继续用旧句柄），改名后放入新文件，游戏重启即生效。
  - 挪走的旧文件命名为 *.locked-<时间戳>，游戏退出后可删除；本脚本每次部署时顺带
    清理 24 小时前的 *.locked-* 残留。
"""
import os, shutil, sys, time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
STAGE = os.path.join(ROOT, "publish", ".stage", "RimWorldMCP")
LIVE = os.path.join(ROOT, "publish", "RimWorldMCP")
LOCK_SUFFIX_MARK = ".locked-"


def deploy_file(src, dst):
    if os.path.exists(dst):
        # 内容一致则跳过（保留 mtime，减少无谓改名）
        with open(src, "rb") as a, open(dst, "rb") as b:
            if a.read() == b.read():
                return "skip"
    try:
        shutil.copy2(src, dst)
        return "copy"
    except PermissionError:
        locked = f"{dst}{LOCK_SUFFIX_MARK}{int(time.time())}"
        os.rename(dst, locked)  # 被 game 进程锁定：改名挪走（FILE_SHARE_DELETE 允许）
        shutil.copy2(src, dst)
        return "swap"


def remove_extra(live_files):
    removed = []
    for rel in live_files:
        dst = os.path.join(LIVE, rel)
        try:
            os.remove(dst)
            removed.append(rel)
        except PermissionError:
            locked = f"{dst}{LOCK_SUFFIX_MARK}{int(time.time())}"
            os.rename(dst, locked)
            removed.append(f"{rel} (locked→moved)")
    return removed


def collect(root):
    out = []
    for base, _, files in os.walk(root):
        for f in files:
            full = os.path.join(base, f)
            out.append(os.path.relpath(full, root))
    return set(out)


def gc_locked():
    now = time.time()
    cleaned = []
    for base, _, files in os.walk(LIVE):
        for f in files:
            if LOCK_SUFFIX_MARK in f:
                full = os.path.join(base, f)
                try:
                    if now - os.path.getmtime(full) > 86400:
                        os.remove(full)
                        cleaned.append(os.path.relpath(full, LIVE))
                except OSError:
                    pass
    return cleaned


def main():
    check_only = "--check" in sys.argv
    if not os.path.isdir(STAGE):
        print(f"暂存目录不存在: {STAGE}\n请先 dotnet build RimWorldAI.sln")
        sys.exit(1)
    if not os.path.isdir(LIVE):
        shutil.copytree(STAGE, LIVE)
        print(f"正式目录不存在，全量复制: {LIVE}")
        return

    stage_files = collect(STAGE)
    live_files = collect(LIVE) - stage_files
    if check_only:
        print(f"暂存 {len(stage_files)} 个文件；待部署 {len([f for f in stage_files if os.path.exists(os.path.join(LIVE, f))])} 个已存在；正式目录多余 {len(live_files)} 个")
        return

    actions = {}
    for rel in sorted(stage_files):
        src, dst = os.path.join(STAGE, rel), os.path.join(LIVE, rel)
        os.makedirs(os.path.dirname(dst), exist_ok=True)
        actions.setdefault(deploy_file(src, dst), []).append(rel)

    removed = remove_extra(live_files)
    cleaned = gc_locked()
    print(f"部署完成: 新增/更新 {len(actions.get('copy', []))}, 换锁更新 {len(actions.get('swap', []))}, "
          f"跳过(相同) {len(actions.get('skip', []))}, 移除多余 {len(removed)}, 清理过期锁定残留 {len(cleaned)}")
    if actions.get("swap"):
        print("提示: 有 DLL 被运行中的游戏锁定，已改名替换——重启游戏后生效。")


if __name__ == "__main__":
    main()
