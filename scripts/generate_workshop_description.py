#!/usr/bin/env python3
"""生成 Steam 创意工坊的简介，并同步 README 的「工具清单」一节。

用法:
  python scripts/generate_workshop_description.py            # 先做一致性检查，不一致时提醒，然后生成
  python scripts/generate_workshop_description.py --strict   # 数据源不一致时中止，不写任何文件

输入:
  Tools/*.cs        每个实现 ITool 的类的 Name 与 Description
  resource/Languages/ChineseSimplified/Keyed/RimWorldMCP_Tools.xml    工具的中文名
  CLAUDE.md         「Tool 清单」一节给出工具的分类，以及分类内的先后顺序
  scripts/workshop_description_template.bbcode    手写的介绍段落

输出:
  resource/About/RimWorldMCP_<物品ID>.bbcode    工坊简介。工坊页面只渲染 BBCode，不渲染 Markdown
  README.md 的「工具清单」一节                    Markdown 表格，README 的其余内容不改动

模板里可以写三个占位符：{{tool_count}} 是工具总数，{{category_count}} 是分类数，
{{tool_categories}} 展开成按分类列出工具名的那一段。CLAUDE.md 没有归类的工具归入「未分类」一节。
生成之后用 scripts/publish_workshop.py 上传。
"""

import argparse
import os
import re
import sys
import xml.etree.ElementTree as ET
from collections import Counter
from typing import NamedTuple

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

PUBLISHED_FILE_ID = "3732261759"
TRANSLATION_REL = "resource/Languages/ChineseSimplified/Keyed/RimWorldMCP_Tools.xml"
TOOLS_DIR = os.path.join(ROOT, "Tools")
TRANSLATION_FILE = os.path.join(ROOT, *TRANSLATION_REL.split("/"))
CLAUDE_MD = os.path.join(ROOT, "CLAUDE.md")
TEMPLATE_FILE = os.path.join(ROOT, "scripts", "workshop_description_template.bbcode")
README_FILE = os.path.join(ROOT, "README.md")
BBCODE_FILE = os.path.join(ROOT, "resource", "About", f"RimWorldMCP_{PUBLISHED_FILE_ID}.bbcode")

# 简介的内容由下面这些文件决定。scripts/publish_workshop.py 上传前检查它们有没有未提交的改动。
INPUT_PATHS = (
    "Tools",
    "CLAUDE.md",
    TRANSLATION_REL,
    "scripts/generate_workshop_description.py",
    "scripts/workshop_description_template.bbcode",
)

# Steam 的文档只说描述的长度受常量 k_cchPublishedDocumentDescriptionMax 限制，没有给出数值，也没有说明按字符
# 还是按字节计。社区资料给出的数值是 8000，这里按 UTF-8 字节数计，它是两种口径里更严的一种。
MAX_DESCRIPTION_BYTES = 8000

TRANSLATION_KEY_PREFIX = "RimWorldMCP_Tool_"
TOOL_LIST_HEADING = "## Tool 清单"
TOOL_LIST_TITLE = "Tool 清单"
README_SECTION_TITLE = "工具清单"
README_HEADING = f"## {README_SECTION_TITLE}"
README_GENERATED_NOTE = "<!-- 本节由 scripts/generate_workshop_description.py 生成，手工修改的内容会在下次生成时被覆盖 -->"
TOOL_SECTION_TITLE = "工具一览"
UNSORTED_CATEGORY = "未分类"

TOOL_NAME_RE = re.compile(r"[a-z][a-z0-9_]*")
CLASS_RE = re.compile(r"\b(?P<mods>(?:[A-Za-z_]+\s+)*class)\s+(?P<name>\w+)\s*:\s*(?P<bases>[^{]+)\{")
NAME_RE = re.compile(r'public\s+string\s+Name\s*=>\s*"([^"]*)"\s*;')
DESCRIPTION_RE = re.compile(r"public\s+string\s+Description\s*=>")
LITERAL_RE = re.compile(r'\s*"((?:[^"\\]|\\.)*)"\s*(\+|;)')
ESCAPE_RE = re.compile(r"\\(.)")
C_SHARP_ESCAPES = {"n": "\n", "r": "\r", "t": "\t", "0": "\0", '"': '"', "\\": "\\", "'": "'"}
UNKNOWN_PLACEHOLDER_RE = re.compile(r"\{\{(\w+)\}\}")
MARKDOWN_LINE_RE = re.compile(r"^(?:#{1,6}\s|\|)", re.MULTILINE)
TABLE_TOOL_RE = re.compile(r"\[tr\]\[td\]([a-z][a-z0-9_]*)\[/td\]")
SECTION_HEADING_RE = re.compile(r"^\[h2\](.+?)\[/h2\]", re.MULTILINE)
LIST_LINE_START_RE = re.compile(r"`[a-z][a-z0-9_]*`(?:（|、|/|,|，|$)")


class GenerateError(Exception):
    """生成无法继续，原因写在异常文本里。"""


class Tool(NamedTuple):
    name: str
    description: str
    file: str


class Consistency(NamedTuple):
    missing_translation: list
    orphan_translation: list
    missing_in_claude_md: list
    unknown_in_claude_md: list
    repeated_in_claude_md: list


class Sources(NamedTuple):
    tools: dict
    chinese_names: dict
    groups: list
    issues: Consistency


class Generation(NamedTuple):
    bbcode: str
    readme_section: str
    issues: Consistency


def repo_relative(path):
    return os.path.relpath(path, ROOT).replace(os.sep, "/")


def read_raw(path, label):
    """按 UTF-8 读出文件的原始文本，保留换行符与开头的 BOM。"""
    try:
        with open(path, "r", encoding="utf-8", newline="") as handle:
            return handle.read()
    except (OSError, UnicodeError) as error:
        raise GenerateError(f"无法读取{label} {repo_relative(path)}：{error}") from error


def read_text(path, label):
    return read_raw(path, label).replace("\r\n", "\n").lstrip("\ufeff")


def newline_of(text):
    return "\r\n" if "\r\n" in text else "\n"


def unescape_c_sharp(text):
    return ESCAPE_RE.sub(lambda match: C_SHARP_ESCAPES.get(match.group(1), match.group(0)), text)


def parse_description(source, where):
    """取出 Description 属性的值。它必须是由字符串字面量用 + 连接起来的表达式。"""
    starts = list(DESCRIPTION_RE.finditer(source))
    if len(starts) != 1:
        raise GenerateError(f"{where} 里找到 {len(starts)} 处 string Description 声明，应当只有 1 处")
    parts, position = [], starts[0].end()
    while True:
        match = LITERAL_RE.match(source, position)
        if not match:
            raise GenerateError(f"{where} 的 Description 不是由字符串字面量用 + 连接而成的，脚本读不出它的值")
        parts.append(unescape_c_sharp(match.group(1)))
        position = match.end()
        if match.group(2) == ";":
            return "".join(parts)


def load_tools():
    """读取 Tools/*.cs 里每个 ITool 实现类的 Name 与 Description，返回 {工具名: Tool}。"""
    tools = {}
    try:
        file_names = sorted(os.listdir(TOOLS_DIR))
    except OSError as error:
        raise GenerateError(f"无法读取 Tools/ 目录：{error}") from error
    for file_name in file_names:
        if not file_name.endswith(".cs"):
            continue
        where = f"Tools/{file_name}"
        source = read_text(os.path.join(TOOLS_DIR, file_name), "工具源码")
        classes = [match for match in CLASS_RE.finditer(source)
                   if "ITool" in re.findall(r"\w+", match.group("bases"))
                   and "abstract" not in match.group("mods").split()]
        if not classes:
            continue
        if len(classes) > 1:
            raise GenerateError(f"{where} 里有 {len(classes)} 个 ITool 实现类；脚本按一个文件一个工具读取，请把它们拆到不同的文件")
        names = NAME_RE.findall(source)
        if len(names) != 1:
            raise GenerateError(f"{where} 里找到 {len(names)} 处 string Name 声明，应当只有 1 处")
        name = names[0]
        if not TOOL_NAME_RE.fullmatch(name):
            raise GenerateError(f"{where} 的工具名 {name} 不是由小写字母、数字和下划线组成的")
        if name in tools:
            raise GenerateError(f"工具名 {name} 同时出现在 {tools[name].file} 和 {where} 里")
        tools[name] = Tool(name, parse_description(source, where), where)
    if not tools:
        raise GenerateError("Tools/ 目录下没有找到 ITool 的实现类")
    return tools


def load_chinese_names():
    """读取简体中文翻译表，返回 {工具名: 中文名}。"""
    try:
        root = ET.parse(TRANSLATION_FILE).getroot()
    except ET.ParseError as error:
        raise GenerateError(f"翻译表 {TRANSLATION_REL} 不是合法的 XML：{error}") from error
    return {element.tag[len(TRANSLATION_KEY_PREFIX):]: (element.text or "").strip()
            for element in root if element.tag.startswith(TRANSLATION_KEY_PREFIX)}


def parse_tool_list_line(line):
    """解析「`tool_a`、`tool_b`（说明）、`tool_c`/`tool_d`」这样的工具清单行，返回其中的工具名。

    括号里的说明文字不参与解析，所以说明中提到的其他工具名不会被当成本分类的成员。
    这一行的第一个工具名后面必须紧跟括号、分隔符或行尾，正文因此不会被当成清单，此时返回 None。
    """
    if not LIST_LINE_START_RE.match(line):
        return None
    names, depth, position = [], 0, 0
    while position < len(line):
        char = line[position]
        if char == "`":
            end = line.find("`", position + 1)
            if end < 0:
                break
            token = line[position + 1:end]
            if depth == 0 and TOOL_NAME_RE.fullmatch(token):
                names.append(token)
            position = end + 1
        else:
            if char == "（":
                depth += 1
            elif char == "）" and depth:
                depth -= 1
            position += 1
    return names


def load_claude_list():
    """读取 CLAUDE.md「Tool 清单」一节，返回 [(分类名, [工具名, ...]), ...]，顺序与文档一致。"""
    lines = read_text(CLAUDE_MD, "项目说明").split("\n")
    starts = [index for index, line in enumerate(lines) if line.startswith(TOOL_LIST_HEADING)]
    if len(starts) != 1:
        raise GenerateError(f"CLAUDE.md 里找到 {len(starts)} 处「{TOOL_LIST_HEADING}」标题，应当只有 1 处")
    listed, category = [], None
    for line in lines[starts[0] + 1:]:
        stripped = line.strip()
        if stripped.startswith("## "):
            break
        if stripped.startswith("### "):
            category = stripped[4:].strip()
            continue
        if category is None or not stripped:
            continue
        names = parse_tool_list_line(stripped)
        if names:
            listed.append((category, names))
        category = None
    if not listed:
        raise GenerateError(f"CLAUDE.md 的「{TOOL_LIST_TITLE}」一节里没有解析出任何工具，请检查各分类的写法")
    return listed


def check_consistency(tools, chinese_names, listed):
    """比较源码、翻译表与 CLAUDE.md 三处数据，返回互相对不上的工具名。"""
    occurrences = Counter(name for _, names in listed for name in names)
    return Consistency(
        missing_translation=sorted(set(tools) - set(chinese_names)),
        orphan_translation=sorted(set(chinese_names) - set(tools)),
        missing_in_claude_md=sorted(set(tools) - set(occurrences)),
        unknown_in_claude_md=sorted(set(occurrences) - set(tools)),
        repeated_in_claude_md=sorted(name for name, count in occurrences.items() if count > 1),
    )


def describe_issues(issues):
    """把不一致的工具名写成句子，每一类不一致一句；没有不一致时返回空列表。"""
    tool_list = f"CLAUDE.md 的「{TOOL_LIST_TITLE}」一节"
    lines = []
    if issues.missing_translation:
        lines.append(f"源码里有 {len(issues.missing_translation)} 个工具在翻译表 {TRANSLATION_REL} 里没有条目：{'、'.join(issues.missing_translation)}")
    if issues.orphan_translation:
        lines.append(f"翻译表 {TRANSLATION_REL} 里有 {len(issues.orphan_translation)} 个条目对应的工具已经不存在：{'、'.join(issues.orphan_translation)}")
    if issues.missing_in_claude_md:
        lines.append(f"{tool_list}漏列了 {len(issues.missing_in_claude_md)} 个工具：{'、'.join(issues.missing_in_claude_md)}（生成时它们归入「{UNSORTED_CATEGORY}」一节）")
    if issues.unknown_in_claude_md:
        lines.append(f"{tool_list}列出了 {len(issues.unknown_in_claude_md)} 个源码里没有的工具：{'、'.join(issues.unknown_in_claude_md)}")
    if issues.repeated_in_claude_md:
        lines.append(f"{tool_list}在多个分类下重复列出了 {len(issues.repeated_in_claude_md)} 个工具：{'、'.join(issues.repeated_in_claude_md)}（生成时按第一次出现的分类归类）")
    return lines


def load_sources():
    """读取三处数据源，做完一致性检查和归类，但不渲染任何内容。"""
    tools = load_tools()
    chinese_names = load_chinese_names()
    listed = load_claude_list()
    issues = check_consistency(tools, chinese_names, listed)

    members, category_of = {}, {}
    for category, names in listed:
        for name in names:
            if name in tools and name not in category_of:
                category_of[name] = category
                members.setdefault(category, []).append(name)
    groups = [(category, members[category]) for category in dict.fromkeys(name for name, _ in listed) if category in members]
    unsorted = sorted(set(tools) - set(category_of))
    if unsorted:
        groups.append((UNSORTED_CATEGORY, unsorted))
    return Sources(tools, chinese_names, groups, issues)


def measure_sections(bbcode):
    """按 [h2] 标题把简介分段，返回 [(部分名, UTF-8 字节数)]。"""
    headings = list(SECTION_HEADING_RE.finditer(bbcode))
    sections = []
    opening = bbcode[:headings[0].start()] if headings else bbcode
    if opening.strip():
        sections.append(("标题部分", len(opening.encode("utf-8"))))
    for index, heading in enumerate(headings):
        end = headings[index + 1].start() if index + 1 < len(headings) else len(bbcode)
        sections.append((heading.group(1), len(bbcode[heading.start():end].encode("utf-8"))))
    return sections


def check_bbcode(bbcode, tool_names):
    unknown = sorted({match.group(1) for match in UNKNOWN_PLACEHOLDER_RE.finditer(bbcode)})
    if unknown:
        raise GenerateError(f"模板里有脚本不认识的占位符：{'、'.join('{{' + name + '}}' for name in unknown)}")
    listed = sorted({match.group(1) for match in TABLE_TOOL_RE.finditer(bbcode)} - tool_names)
    if listed:
        raise GenerateError(f"模板的表格里列出了源码中不存在的工具：{'、'.join(listed)}")
    markdown_lines = [bbcode.count("\n", 0, match.start()) + 1 for match in MARKDOWN_LINE_RE.finditer(bbcode)]
    if markdown_lines:
        raise GenerateError(f"生成后的简介里有 {len(markdown_lines)} 行是 Markdown 的写法（以 # 或 | 开头），工坊页面不会渲染它们："
                            f"第 {'、'.join(map(str, markdown_lines[:10]))} 行。请把模板里对应的段落改成 BBCode")
    size = len(bbcode.encode("utf-8"))
    if size <= MAX_DESCRIPTION_BYTES:
        return
    sections = sorted(measure_sections(bbcode), key=lambda section: section[1], reverse=True)
    longest = sections[0][0]
    origin = "这一部分由分类与工具名生成，其余各部分是模板里的手写内容" if longest == TOOL_SECTION_TITLE else "这一部分是模板里的手写内容"
    raise GenerateError(f"生成后的简介有 {size} 字节，超过上限 {MAX_DESCRIPTION_BYTES} 字节。各部分的字节数从多到少是："
                        f"{'、'.join(f'{name} {count} 字节' for name, count in sections)}。最长的是「{longest}」，{origin}")


def render_bbcode(groups):
    template = read_text(TEMPLATE_FILE, "简介模板")
    tool_count = sum(len(names) for _, names in groups)
    categories = "\n\n".join(f"[h3]{category} ({len(names)})[/h3]\n{', '.join(names)}" for category, names in groups)
    return (template.replace("{{tool_categories}}", categories)
            .replace("{{tool_count}}", str(tool_count))
            .replace("{{category_count}}", str(len(groups))))


def summary_cell(description):
    """README 表格里的一句话说明：取描述的第一句，并转义会破坏 Markdown 表格的字符。"""
    head = description.split("。", 1)[0]
    return " ".join(head.split()).replace("|", "\\|").replace("<", "&lt;").replace(">", "&gt;")


def render_readme_section(sources):
    tool_count = sum(len(names) for _, names in sources.groups)
    lines = [
        README_HEADING,
        "",
        README_GENERATED_NOTE,
        "",
        f"共 {tool_count} 个工具，分 {len(sources.groups)} 类。「中文名」一列取自简体中文翻译，「说明」一列取自各工具描述的第一句话；"
        "完整的描述与参数以 MCP 客户端的 `tools/list` 输出为准。",
        "",
    ]
    for category, names in sources.groups:
        lines += [f"### {category} ({len(names)})", "", "| 工具 | 中文名 | 说明 |", "| --- | --- | --- |"]
        lines += [f"| `{name}` | {sources.chinese_names.get(name, '—')} | {summary_cell(sources.tools[name].description)} |"
                  for name in names]
        lines += [""]
    return "\n".join(lines)


def generate_from(sources):
    """由读好的数据源渲染简介与 README 的工具清单，不做任何写入。"""
    bbcode = render_bbcode(sources.groups)
    check_bbcode(bbcode, set(sources.tools))
    return Generation(bbcode, render_readme_section(sources), sources.issues)


def generate():
    """生成简介与 README 的工具清单，只读不写，供 scripts/publish_workshop.py 核对。"""
    return generate_from(load_sources())


def write_bbcode(bbcode):
    """写入简介；换行风格跟随原有文件，内容没有变化时不写。"""
    if not os.path.exists(BBCODE_FILE):
        os.makedirs(os.path.dirname(BBCODE_FILE), exist_ok=True)
        with open(BBCODE_FILE, "wb") as handle:
            handle.write(bbcode.encode("utf-8"))
        return True
    existing = read_raw(BBCODE_FILE, "简介")
    if existing.replace("\r\n", "\n") == bbcode:
        return False
    with open(BBCODE_FILE, "wb") as handle:
        handle.write(bbcode.replace("\n", newline_of(existing)).encode("utf-8"))
    return True


def update_readme(section):
    """把 README 里「## 工具清单」到下一个二级标题之前的内容换成 section，其余内容原样保留。"""
    raw = read_raw(README_FILE, "README")
    readme = raw.replace("\r\n", "\n")
    lines = readme.split("\n")
    starts = [index for index, line in enumerate(lines) if line.rstrip() == README_HEADING]
    if len(starts) != 1:
        raise GenerateError(f"README.md 里找到 {len(starts)} 处「{README_HEADING}」标题，应当只有 1 处")
    end, in_fence = len(lines), False
    for index in range(starts[0] + 1, len(lines)):
        if lines[index].startswith("```"):
            in_fence = not in_fence
        elif not in_fence and lines[index].startswith("## "):
            end = index
            break
    updated = "\n".join(lines[:starts[0]] + section.split("\n") + lines[end:])
    if updated == readme:
        return False
    with open(README_FILE, "wb") as handle:
        handle.write(updated.replace("\n", newline_of(raw)).encode("utf-8"))
    return True


def main():
    # 输出被重定向时，中文 Windows 上的 Python 默认按 GBK 输出，遇到 GBK 以外的字符还会让打印本身出错；统一成 UTF-8
    for stream in (sys.stdout, sys.stderr):
        stream.reconfigure(encoding="utf-8", errors="backslashreplace")

    parser = argparse.ArgumentParser(description="生成 Steam 创意工坊的简介，并同步 README 的工具清单")
    parser.add_argument("--strict", action="store_true", help="数据源不一致时中止，不写任何文件")
    args = parser.parse_args()

    try:
        sources = load_sources()
        lines = describe_issues(sources.issues)
        if lines:
            print(f"一致性检查发现 {len(lines)} 类不一致：")
            for line in lines:
                print(f"  [提醒] {line}")
            if args.strict:
                print("已中止：数据源存在不一致。修正上面列出的文件后重试，或者去掉 --strict，让脚本在提醒之后继续生成。")
                return 1
        else:
            print("一致性检查通过：源码、翻译表与 CLAUDE.md 三处数据源互相对得上。")

        generation = generate_from(sources)
        tool_count = sum(len(names) for _, names in sources.groups)
        size = len(generation.bbcode.encode("utf-8"))
        if write_bbcode(generation.bbcode):
            print(f"已生成 {repo_relative(BBCODE_FILE)}：{tool_count} 个工具，{len(sources.groups)} 个分类，"
                  f"{len(generation.bbcode)} 个字符，{size} 字节（上限 {MAX_DESCRIPTION_BYTES} 字节）")
        else:
            print(f"{repo_relative(BBCODE_FILE)} 与生成结果一致，没有改动：{tool_count} 个工具，{len(sources.groups)} 个分类，"
                  f"{len(generation.bbcode)} 个字符，{size} 字节（上限 {MAX_DESCRIPTION_BYTES} 字节）")
        if update_readme(generation.readme_section):
            print(f"已更新 README.md 的「{README_SECTION_TITLE}」一节，其余内容没有改动")
        else:
            print(f"README.md 的「{README_SECTION_TITLE}」一节与生成结果一致，没有改动")
    except GenerateError as error:
        print(f"错误：{error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
