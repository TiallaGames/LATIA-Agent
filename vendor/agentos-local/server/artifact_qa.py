import json
import re
import sys
import zipfile
from pathlib import Path, PurePosixPath
from xml.etree import ElementTree as ET


def issue(code, severity, title, location, evidence, recommendation):
    return {
        "code": code,
        "severity": severity,
        "title": title,
        "location": location,
        "evidence": str(evidence)[:1000],
        "recommendation": recommendation,
    }


def inspect_zip(file_path):
    issues = []
    names = []
    roots = {}
    try:
        with zipfile.ZipFile(file_path) as archive:
            names = archive.namelist()
            damaged = archive.testzip()
            if damaged:
                issues.append(issue("ZIP_CRC_ERROR", "high", "压缩包存在 CRC 错误", damaged, damaged, "重新生成或修复文件包后再验收。"))
            name_set = set(names)
            for name in names:
                if name.endswith((".xml", ".rels")):
                    try:
                        roots[name] = ET.fromstring(archive.read(name))
                    except Exception as exc:
                        issues.append(issue("XML_INVALID", "high", "XML 部件无法解析", name, exc, "修复对应 XML 部件；此错误可能使 Office 无法打开文件。"))
                if name.endswith(".rels") and name in roots:
                    if name == "_rels/.rels":
                        base = ""
                    elif "/_rels/" in name:
                        base = name.split("/_rels/", 1)[0]
                    else:
                        continue
                    for rel in roots[name]:
                        target = rel.attrib.get("Target", "")
                        if rel.attrib.get("TargetMode") == "External" or not target:
                            continue
                        if target.startswith("/"):
                            resolved = target.lstrip("/")
                        else:
                            resolved = str(PurePosixPath(base, target))
                            parts = []
                            for part in PurePosixPath(resolved).parts:
                                if part == "..":
                                    if parts:
                                        parts.pop()
                                elif part not in ("", "."):
                                    parts.append(part)
                            resolved = "/".join(parts)
                        if resolved not in name_set:
                            issues.append(issue(
                                "BROKEN_RELATIONSHIP", "high", "内部关系指向不存在的部件", name,
                                f"Target={target}；解析为 {resolved}",
                                "恢复缺失部件或修正关系 Target；不要仅凭 Office 的自动修复结果判定通过。",
                            ))
    except zipfile.BadZipFile as exc:
        issues.append(issue("ZIP_INVALID", "high", "文件不是有效的 Office Open XML 包", str(file_path), exc, "确认扩展名与实际格式一致，并重新生成文件。"))
    return issues, names, roots


def inspect_pptx(file_path):
    issues, names, roots = inspect_zip(file_path)
    slide_names = sorted(
        [name for name in names if re.fullmatch(r"ppt/slides/slide\d+\.xml", name)],
        key=lambda name: int(re.search(r"(\d+)", PurePosixPath(name).stem).group(1)),
    )
    if not slide_names:
        issues.append(issue("PPT_NO_SLIDES", "high", "演示文稿没有可识别的幻灯片", "ppt/slides", "0 页", "检查包结构并重新导出 PPTX。"))
    slides = []
    fonts = set()
    text_ns = "{http://schemas.openxmlformats.org/drawingml/2006/main}t"
    picture_ns = "{http://schemas.openxmlformats.org/presentationml/2006/main}pic"
    for index, name in enumerate(slide_names, 1):
        root = roots.get(name)
        if root is None:
            continue
        texts = [element.text or "" for element in root.iter(text_ns)]
        joined = " ".join(text.strip() for text in texts if text.strip())
        pictures = sum(1 for _ in root.iter(picture_ns))
        if not joined and pictures == 0:
            issues.append(issue("PPT_EMPTY_SLIDE", "warning", "页面没有文本或图片", f"第 {index} 页", name, "确认这是否为刻意留白；否则补充内容。"))
        slides.append({"slide": index, "textChars": len(joined), "pictures": pictures, "preview": joined[:180]})
        for element in root.iter():
            typeface = element.attrib.get("typeface")
            if typeface:
                fonts.add(typeface)
    return {
        "summary": {"slideCount": len(slide_names), "fontReferences": sorted(fonts)},
        "slides": slides,
        "issues": issues,
        "limitations": ["未调用 Office 或渲染引擎，未验证文本溢出、遮挡、对齐和实际字体替换。"],
    }


def inspect_xlsx(file_path):
    issues, _, _ = inspect_zip(file_path)
    try:
        from openpyxl import load_workbook
        workbook = load_workbook(file_path, read_only=True, data_only=False)
        formulas = 0
        error_cells = 0
        external_formulas = []
        scanned_cells = 0
        truncated = False
        hidden_sheets = []
        for sheet in workbook.worksheets:
            if sheet.sheet_state != "visible":
                hidden_sheets.append(sheet.title)
            for row in sheet.iter_rows():
                for cell in row:
                    scanned_cells += 1
                    if scanned_cells > 300000:
                        truncated = True
                        break
                    value = cell.value
                    if cell.data_type == "e":
                        error_cells += 1
                        issues.append(issue("XLSX_ERROR_CELL", "high", "单元格包含错误值", f"{sheet.title}!{cell.coordinate}", value, "修正错误值来源并重新计算工作簿。"))
                    if cell.data_type == "f" or (isinstance(value, str) and value.startswith("=")):
                        formulas += 1
                        formula = str(value)
                        if "#REF!" in formula:
                            issues.append(issue("XLSX_FORMULA_REF_ERROR", "high", "公式包含失效引用", f"{sheet.title}!{cell.coordinate}", formula, "修复 #REF! 引用后执行全量重算。"))
                        if re.search(r"\[[^\]]+\]", formula):
                            external_formulas.append(f"{sheet.title}!{cell.coordinate}")
                if truncated:
                    break
            if truncated:
                break
        calculation = getattr(workbook, "calculation", None)
        calc_mode = getattr(calculation, "calcMode", None)
        if calc_mode == "manual":
            issues.append(issue("XLSX_MANUAL_CALCULATION", "warning", "工作簿使用手动计算", "工作簿计算设置", calc_mode, "交付前在表格软件中执行全量重算并保存缓存结果。"))
        if external_formulas:
            issues.append(issue("XLSX_EXTERNAL_FORMULAS", "warning", "公式包含外部工作簿引用", ", ".join(external_formulas[:20]), f"{len(external_formulas)} 个公式", "确认接收方可以访问外部源，或将所需数据固化到本工作簿。"))
        if truncated:
            issues.append(issue("XLSX_SCAN_TRUNCATED", "warning", "单元格扫描达到安全上限", "前 300000 个单元格", "扫描已停止", "拆分大型工作簿或增加专门的分片验收。"))
        workbook.close()
        return {
            "summary": {
                "sheetCount": len(workbook.sheetnames),
                "hiddenSheets": hidden_sheets,
                "formulaCount": formulas,
                "errorCellCount": error_cells,
                "calcMode": calc_mode,
                "scannedCells": min(scanned_cells, 300000),
            },
            "issues": issues,
            "limitations": ["未启动 Excel 或 LibreOffice 重算公式，未验证图表渲染、打印区域与视觉布局。"],
        }
    except Exception as exc:
        issues.append(issue("XLSX_READ_FAILED", "high", "工作簿解析失败", str(file_path), exc, "修复文件格式后重试。"))
        return {"summary": {}, "issues": issues, "limitations": ["解析失败，后续检查未完成。"]}


def inspect_pdf(file_path):
    issues = []
    summary = {}
    try:
        from pypdf import PdfReader
        reader = PdfReader(str(file_path), strict=False)
        if reader.is_encrypted:
            try:
                reader.decrypt("")
            except Exception:
                issues.append(issue("PDF_ENCRYPTED", "high", "PDF 已加密，无法读取", str(file_path), "需要密码", "提供可读取的副本或先解除访问限制。"))
                return {"summary": summary, "issues": issues, "limitations": ["加密文件未完成内容检查。"]}
        blank_pages = []
        pages = []
        for index, page in enumerate(reader.pages, 1):
            try:
                text = page.extract_text() or ""
            except Exception as exc:
                issues.append(issue("PDF_TEXT_EXTRACTION_FAILED", "warning", "页面文本提取失败", f"第 {index} 页", exc, "使用 OCR 或视觉渲染补充验收。"))
                text = ""
            text_length = len(text.strip())
            if text_length == 0:
                blank_pages.append(index)
            pages.append({"page": index, "textChars": text_length})
        if blank_pages:
            issues.append(issue("PDF_NO_EXTRACTABLE_TEXT", "warning", "部分页面没有可提取文本", f"第 {blank_pages[:30]} 页", f"{len(blank_pages)} 页", "这些页面可能是扫描件、图片页或刻意留白；需要 OCR 或视觉复核。"))
        metadata = reader.metadata or {}
        summary = {"pageCount": len(reader.pages), "title": str(metadata.get("/Title", "")), "pages": pages}
    except Exception as exc:
        issues.append(issue("PDF_READ_FAILED", "high", "PDF 解析失败", str(file_path), exc, "修复 PDF 或重新导出后重试。"))
    return {
        "summary": summary,
        "issues": issues,
        "limitations": ["未进行页面渲染，未验证字体替换、视觉溢出、表格断页和图像质量。"],
    }


def main():
    file_path = Path(sys.argv[1]).resolve()
    extension = file_path.suffix.lower()
    if extension == ".pptx":
        result = inspect_pptx(file_path)
    elif extension == ".xlsx":
        result = inspect_xlsx(file_path)
    elif extension == ".pdf":
        result = inspect_pdf(file_path)
    else:
        raise ValueError("仅支持 .pptx、.xlsx、.pdf")
    result["fileType"] = extension[1:]
    result["sizeBytes"] = file_path.stat().st_size
    result["status"] = "fail" if any(item["severity"] == "high" for item in result["issues"]) else "needs_review" if result["issues"] else "pass"
    print("AGENTOS_QA_JSON:" + json.dumps(result, ensure_ascii=False))


if __name__ == "__main__":
    main()
