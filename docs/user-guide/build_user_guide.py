#!/usr/bin/env python3
"""Сборка руководства пользователя «4iT Помощник закупок» в PDF (фирменный стиль 4iT).

Запуск:  python3 docs/user-guide/build_user_guide.py [выходной.pdf]
Нужны:   reportlab, svglib, fonttools; шрифты Montserrat (лежат в fonts/) и DejaVu Sans / DejaVu Sans Mono
         для формул и редких символов (Linux: fonts-dejavu-core; Windows: положите DejaVuSans.ttf и
         DejaVuSansMono.ttf в fonts/).
Брендбук 4iT: палитра #98CBF2, #326EB6, #24598D, нейтральные #19171A, #F4F4F4, #DBDBDB;
заголовки — прописные, подзаголовки — Montserrat Medium, основной текст — Montserrat Light.
"""
from __future__ import annotations

import os
import sys
from datetime import date

from fontTools.ttLib import TTFont as FTFont
from reportlab.graphics import renderPDF
from reportlab.graphics.shapes import Group
from reportlab.lib import colors
from reportlab.lib.enums import TA_CENTER
from reportlab.lib.pagesizes import A4
from reportlab.lib.styles import ParagraphStyle
from reportlab.lib.units import mm
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfbase.ttfonts import TTFont
from reportlab.platypus import (BaseDocTemplate, CondPageBreak, Flowable, Frame, Image, KeepTogether,
                                NextPageTemplate, PageBreak, PageTemplate, Paragraph, Spacer, Table, TableStyle)
from reportlab.platypus.tableofcontents import TableOfContents
from svglib.svglib import svg2rlg

HERE = os.path.dirname(os.path.abspath(__file__))
IMG = os.path.join(HERE, "img")
BRAND_IMG = os.path.join(IMG, "brand")
OUT = sys.argv[1] if len(sys.argv) > 1 else os.path.join(HERE, "user-guide.pdf")

# ---------------------------------------------------------------- шрифты
FONT_DIRS = [os.path.join(HERE, "fonts"), "/usr/share/fonts/truetype/dejavu", "/usr/local/share/fonts/asi-document",
             r"C:\Windows\Fonts"]


def find_font(name: str) -> str:
    for d in FONT_DIRS:
        p = os.path.join(d, name)
        if os.path.exists(p):
            return p
    raise SystemExit(f"Не найден шрифт {name}. Положите его в {FONT_DIRS[0]}")


FONTS = {
    "Body": "Montserrat-Light.ttf",        # основной текст
    "Body-Bold": "Montserrat-SemiBold.ttf",  # выделение в тексте
    "Medium": "Montserrat-Medium.ttf",     # подзаголовки, шапки таблиц
    "Head": "Montserrat-Regular.ttf",      # заголовки прописными
    "Sym": "DejaVuSans.ttf",               # символы, которых нет в Montserrat
    "Mono": "DejaVuSansMono.ttf",          # формулы
}
for alias, file in FONTS.items():
    pdfmetrics.registerFont(TTFont(alias, find_font(file)))
pdfmetrics.registerFontFamily("Body", normal="Body", bold="Body-Bold", italic="Body", boldItalic="Body-Bold")
pdfmetrics.registerFontFamily("Medium", normal="Medium", bold="Body-Bold", italic="Medium", boldItalic="Body-Bold")
pdfmetrics.registerFontFamily("Head", normal="Head", bold="Body-Bold", italic="Head", boldItalic="Body-Bold")

# Символы, которых нет в Montserrat, автоматически выводятся шрифтом DejaVu Sans.
_CMAP = set(FTFont(find_font(FONTS["Body"])).getBestCmap())


def fix(text: str) -> str:
    out, in_tag = [], False
    for ch in text:
        if ch == "<":
            in_tag = True
        elif ch == ">":
            in_tag = False
        if not in_tag and ord(ch) > 127 and ord(ch) not in _CMAP:
            out.append(f'<font name="Sym">{ch}</font>')
        else:
            out.append(ch)
    return "".join(out)


# ---------------------------------------------------------------- фирменная палитра 4iT
BRAND_LIGHT = colors.HexColor("#98CBF2")
BRAND = colors.HexColor("#326EB6")
BRAND_DARK = colors.HexColor("#24598D")
BRAND_DEEP = colors.HexColor("#1E4A77")
INK = colors.HexColor("#19171A")
BG = colors.HexColor("#F4F4F4")
LINE = colors.HexColor("#DBDBDB")
MUTED = colors.HexColor("#5B5960")
TINT = colors.HexColor("#EAF3FC")
WARN_BG = colors.HexColor("#FFF6E0")
WARN_LINE = colors.HexColor("#E0A800")
TAGLINE = "автоматизация · ответственность · прозрачность · вовлеченность"

PAGE_W, PAGE_H = A4
MARGIN_X = 18 * mm
CONTENT_W = PAGE_W - 2 * MARGIN_X

st = {
    "body": ParagraphStyle("body", fontName="Body", fontSize=9.6, leading=14.4, textColor=INK, spaceAfter=5),
    "lead": ParagraphStyle("lead", fontName="Body", fontSize=10.4, leading=15.4, textColor=INK, spaceAfter=7),
    "small": ParagraphStyle("small", fontName="Body", fontSize=8.3, leading=11.6, textColor=MUTED),
    "caption": ParagraphStyle("caption", fontName="Body", fontSize=8, leading=11, textColor=MUTED,
                              alignment=TA_CENTER, spaceBefore=3, spaceAfter=10),
    "h1": ParagraphStyle("h1", fontName="Head", fontSize=17, leading=22, textColor=BRAND_DARK,
                         spaceBefore=2, spaceAfter=2, textTransform="uppercase"),
    "h2": ParagraphStyle("h2", fontName="Medium", fontSize=12, leading=16, textColor=INK,
                         spaceBefore=10, spaceAfter=5),
    "h3": ParagraphStyle("h3", fontName="Medium", fontSize=10.2, leading=14, textColor=BRAND_DARK,
                         spaceBefore=7, spaceAfter=3),
    "bullet": ParagraphStyle("bullet", fontName="Body", fontSize=9.6, leading=14, textColor=INK,
                             leftIndent=13, bulletIndent=3, spaceAfter=2.5, bulletFontName="Medium",
                             bulletColor=BRAND),
    "cell": ParagraphStyle("cell", fontName="Body", fontSize=8.5, leading=11.8, textColor=INK),
    "cellb": ParagraphStyle("cellb", fontName="Medium", fontSize=8.5, leading=11.8, textColor=INK),
    "head": ParagraphStyle("head", fontName="Medium", fontSize=8.2, leading=11, textColor=colors.white),
    "formula": ParagraphStyle("formula", fontName="Mono", fontSize=8.4, leading=12.2, textColor=INK),
    "note": ParagraphStyle("note", fontName="Body", fontSize=9, leading=13, textColor=INK),
}


def P(text, style="body"):
    return Paragraph(fix(text), st[style] if isinstance(style, str) else style)


def bullets(items, numbered=False):
    res = []
    for i, it in enumerate(items, 1):
        res.append(Paragraph(fix(it), st["bullet"], bulletText=f"{i}." if numbered else "■"))
    return res


def table(rows, widths, header=True, first_bold=False):
    data = []
    for r_i, row in enumerate(rows):
        line = []
        for c_i, cell in enumerate(row):
            if header and r_i == 0:
                line.append(P(cell.upper() if len(cell) < 40 else cell, "head"))
            elif first_bold and c_i == 0:
                line.append(P(cell, "cellb"))
            elif isinstance(cell, str) and cell.startswith("§"):
                line.append(P(cell[1:], "formula"))
            else:
                line.append(P(cell, "cell"))
        data.append(line)
    t = Table(data, colWidths=[w * CONTENT_W for w in widths], repeatRows=1 if header else 0)
    style = [
        ("VALIGN", (0, 0), (-1, -1), "TOP"),
        ("LEFTPADDING", (0, 0), (-1, -1), 6), ("RIGHTPADDING", (0, 0), (-1, -1), 6),
        ("TOPPADDING", (0, 0), (-1, -1), 4), ("BOTTOMPADDING", (0, 0), (-1, -1), 4),
        ("LINEBELOW", (0, 0), (-1, -1), 0.4, LINE),
    ]
    if header:
        style += [("BACKGROUND", (0, 0), (-1, 0), BRAND_DARK),
                  ("LINEBELOW", (0, 0), (-1, 0), 1.6, BRAND_LIGHT)]
        for i in range(2, len(rows), 2):
            style.append(("BACKGROUND", (0, i), (-1, i), BG))
    else:
        style += [("LINEABOVE", (0, 0), (-1, 0), 0.4, LINE)]
    t.setStyle(TableStyle(style))
    t.spaceAfter = 8
    t.spaceBefore = 2
    return t


def note(text, kind="info", title=None):
    bg, line = (TINT, BRAND) if kind == "info" else (WARN_BG, WARN_LINE)
    if title is None:
        title = "Совет" if kind == "info" else "Важно"
    body = f'<font name="Medium" color="{line.hexval().replace("0x", "#")}">{title.upper()}</font><br/>{text}'
    t = Table([[P(body, "note")]], colWidths=[CONTENT_W])
    t.setStyle(TableStyle([
        ("BACKGROUND", (0, 0), (-1, -1), bg),
        ("LINEBEFORE", (0, 0), (0, -1), 3, line),
        ("LEFTPADDING", (0, 0), (-1, -1), 10), ("RIGHTPADDING", (0, 0), (-1, -1), 9),
        ("TOPPADDING", (0, 0), (-1, -1), 7), ("BOTTOMPADDING", (0, 0), (-1, -1), 7),
    ]))
    t.spaceBefore = 3
    t.spaceAfter = 8
    return t


def example(text):
    return note(text, "info", "Пример")


class Bar(Flowable):
    """Фирменная плашка под заголовком главы: короткая синяя линия и голубой хвост."""

    def __init__(self):
        super().__init__()
        self.height = 3 * mm

    def wrap(self, aw, ah):
        return aw, self.height

    def draw(self):
        c = self.canv
        c.setFillColor(BRAND)
        c.rect(0, 1.2 * mm, 22 * mm, 1.3 * mm, stroke=0, fill=1)
        c.setFillColor(BRAND_LIGHT)
        c.rect(23.5 * mm, 1.2 * mm, 8 * mm, 1.3 * mm, stroke=0, fill=1)


def shot(name, caption, width=1.0, max_h=118 * mm):
    path = os.path.join(IMG, name)
    from reportlab.lib.utils import ImageReader
    iw, ih = ImageReader(path).getSize()
    w = CONTENT_W * width
    h = w * ih / iw
    if h > max_h:
        h = max_h
        w = h * iw / ih
    img = Image(path, width=w, height=h)
    frame = Table([[img]], colWidths=[w + 2])
    frame.setStyle(TableStyle([
        ("BOX", (0, 0), (-1, -1), 0.6, LINE),
        ("LINEBELOW", (0, 0), (-1, -1), 1.4, BRAND_LIGHT),
        ("LEFTPADDING", (0, 0), (-1, -1), 1), ("RIGHTPADDING", (0, 0), (-1, -1), 1),
        ("TOPPADDING", (0, 0), (-1, -1), 1), ("BOTTOMPADDING", (0, 0), (-1, -1), 1),
    ]))
    if caption.startswith("Рис."):
        num, _, rest = caption.partition(". ")
        num2, _, rest2 = rest.partition(". ")
        caption = f'<font name="Medium" color="#326EB6">{num}. {num2}.</font> {rest2}'
    kt = KeepTogether([Spacer(1, 3), frame, P(caption, "caption")])
    kt._is_shot = True
    return kt


def glue_shots(flow):
    """Не отрывать заголовок раздела и вводный абзац от следующего за ними скриншота."""
    out = []
    for f in flow:
        if getattr(f, "_is_shot", False):
            back = []
            while out and len(back) < 5:
                prev = out[-1]
                if isinstance(prev, CondPageBreak):
                    out.pop()
                    continue
                if isinstance(prev, Bar):
                    back.insert(0, out.pop())
                    continue
                if isinstance(prev, Paragraph) and prev.style.name in ("body", "lead", "h1", "h2", "h3"):
                    back.insert(0, out.pop())
                    if prev.style.name in ("h2", "h3"):
                        # заголовок главы прямо перед подзаголовком тоже держим вместе
                        while out and isinstance(out[-1], (CondPageBreak, Bar)):
                            item = out.pop()
                            if isinstance(item, Bar):
                                back.insert(0, item)
                        if out and isinstance(out[-1], Paragraph) and out[-1].style.name == "h1":
                            back.insert(0, out.pop())
                        elif back and isinstance(back[0], Bar):
                            out.append(back.pop(0))
                        break
                    if prev.style.name == "h1":
                        break
                    continue
                break
            first = back[0] if back else None
            if first is not None and isinstance(first, Paragraph) and first.style.name in ("h1", "h2", "h3"):
                out.append(CondPageBreak(30 * mm))
                out.append(KeepTogether(back + f._content))
            else:
                out.extend(back)
                out.append(f)
        else:
            out.append(f)
    return out


# ---------------------------------------------------------------- фирменная графика
def _svg(name):
    return svg2rlg(os.path.join(BRAND_IMG, name))


def _tint(node, color):
    """Перекрасить все фигуры рисунка (для водяного знака)."""
    if isinstance(node, Group):
        for ch in node.contents:
            _tint(ch, color)
    else:
        if getattr(node, "fillColor", None) is not None:
            node.fillColor = color
        if getattr(node, "strokeColor", None) is not None:
            node.strokeColor = None


def draw_svg(canv, name, x, y, width, tint=None):
    d = _svg(name)
    if tint is not None:
        _tint(d, tint)
    k = width / d.width
    d.scale(k, k)
    d.width *= k
    d.height *= k
    renderPDF.draw(d, canv, x, y)
    return d.height


# ---------------------------------------------------------------- документ
class GuideDoc(BaseDocTemplate):
    def __init__(self, filename, **kw):
        super().__init__(filename, pagesize=A4, leftMargin=MARGIN_X, rightMargin=MARGIN_X,
                         topMargin=22 * mm, bottomMargin=19 * mm,
                         title="Руководство пользователя «4iT Помощник закупок»",
                         author="Perplexity Computer",
                         subject="Работа с системой рекомендаций закупок «4iT Помощник закупок»: импорт, анализ, "
                                 "поставщики, заказы, отчёты, настройки",
                         keywords="4iT, закупки, аптека, ABC/XYZ, руководство пользователя",
                         creator="4iT Помощник закупок", **kw)
        cover_frame = Frame(MARGIN_X + 4 * mm, 30 * mm, self.width - 8 * mm, PAGE_H - 30 * mm - 62 * mm, id="c")
        frame = Frame(self.leftMargin, self.bottomMargin, self.width, self.height, id="f")
        self.addPageTemplates([
            PageTemplate(id="cover", frames=[cover_frame], onPage=self._cover),
            PageTemplate(id="main", frames=[frame], onPageEnd=self._page),
        ])
        self._chapter = ""
        self._head = None

    def handle_documentBegin(self):
        self._chapter = ""
        super().handle_documentBegin()

    def handle_pageBegin(self):
        self._head = None
        super().handle_pageBegin()

    def afterFlowable(self, flowable):
        # колонтитул: глава, с которой начинается страница
        if self._head is None and "Action" not in type(flowable).__name__ \
                and type(flowable).__name__ not in ("Spacer", "CondPageBreak", "PageBreak", "NextPageTemplate"):
            is_h1 = isinstance(flowable, Paragraph) and flowable.style.name == "h1"
            self._head = flowable.getPlainText() if is_h1 else self._chapter
        if isinstance(flowable, Paragraph):
            name = flowable.style.name
            if name == "toc_h":
                self._chapter = "Содержание"
            if name in ("h1", "h2"):
                text = flowable.getPlainText()
                level = 0 if name == "h1" else 1
                key = f"h{id(flowable)}"
                self.canv.bookmarkPage(key)
                self.canv.addOutlineEntry(text, key, level=level, closed=level > 0)
                self.notify("TOCEntry", (level, text, self.page, key))
                if level == 0:
                    self._chapter = text

    def _cover(self, canv, doc):
        canv.saveState()
        # фон — фирменный градиент, как на странице входа
        p = canv.beginPath()
        p.rect(0, 0, PAGE_W, PAGE_H)
        canv.clipPath(p, stroke=0, fill=0)
        canv.linearGradient(0, PAGE_H, PAGE_W, 0, (BRAND_DARK, BRAND, BRAND_LIGHT), (0, 0.62, 1), extend=True)
        canv.restoreState()
        canv.saveState()
        # водяной знак — шестерёнка
        canv.setFillAlpha(0.13)
        draw_svg(canv, "favicon.svg", PAGE_W - 150 * mm + 60 * mm, -40 * mm, 150 * mm, tint=colors.white)
        canv.restoreState()
        canv.saveState()
        draw_svg(canv, "logo-4it-white.svg", MARGIN_X + 4 * mm, PAGE_H - 44 * mm, 44 * mm)
        canv.setFillColor(BRAND_LIGHT)
        canv.setFont("Medium", 10.5)
        canv.drawString(MARGIN_X + 4 * mm, PAGE_H - 53 * mm, "П О М О Щ Н И К   З А К У П О К")
        canv.setFillColor(colors.white)
        canv.setFont("Body", 8.5)
        canv.drawString(MARGIN_X + 4 * mm, 14 * mm, TAGLINE)
        canv.restoreState()

    def _page(self, canv, doc):
        canv.saveState()
        top = PAGE_H - 14 * mm
        draw_svg(canv, "logo-4it.svg", MARGIN_X, top - 0.6 * mm, 11 * mm)
        canv.setFont("Medium", 7.2)
        canv.setFillColor(BRAND)
        canv.drawString(MARGIN_X + 13.5 * mm, top + 0.6 * mm, "ПОМОЩНИК ЗАКУПОК")
        canv.setFillColor(MUTED)
        canv.setFont("Body", 7.6)
        head = self._head or self._chapter
        if head:
            canv.drawRightString(PAGE_W - MARGIN_X, top + 0.6 * mm, head.upper()[:70])
        canv.setStrokeColor(LINE)
        canv.setLineWidth(0.5)
        canv.line(MARGIN_X, top - 2.6 * mm, PAGE_W - MARGIN_X, top - 2.6 * mm)
        canv.setStrokeColor(BRAND)
        canv.setLineWidth(1.4)
        canv.line(MARGIN_X, top - 2.6 * mm, MARGIN_X + 22 * mm, top - 2.6 * mm)
        # подвал
        canv.setStrokeColor(LINE)
        canv.setLineWidth(0.5)
        canv.line(MARGIN_X, 13 * mm, PAGE_W - MARGIN_X, 13 * mm)
        canv.setFont("Body", 7.4)
        canv.setFillColor(MUTED)
        canv.drawString(MARGIN_X, 8.5 * mm, "Руководство пользователя · " + TAGLINE)
        canv.setFont("Medium", 8)
        canv.setFillColor(BRAND_DARK)
        canv.drawRightString(PAGE_W - MARGIN_X, 8.5 * mm, f"{doc.page}")
        # фирменная полоса по нижнему краю
        canv.setFillColor(BRAND_DARK)
        canv.rect(0, 0, PAGE_W * 0.62, 2.2 * mm, stroke=0, fill=1)
        canv.setFillColor(BRAND)
        canv.rect(PAGE_W * 0.62, 0, PAGE_W * 0.26, 2.2 * mm, stroke=0, fill=1)
        canv.setFillColor(BRAND_LIGHT)
        canv.rect(PAGE_W * 0.88, 0, PAGE_W * 0.12, 2.2 * mm, stroke=0, fill=1)
        canv.restoreState()


def H1(t):
    return [CondPageBreak(60 * mm), Paragraph(t, st["h1"]), Bar(), Spacer(1, 3 * mm)]


def H2(t):
    return [CondPageBreak(38 * mm), Paragraph(t, st["h2"])]


def H3(t):
    return [CondPageBreak(26 * mm), P(t, "h3")]


# ---------------------------------------------------------------- содержание
def build():
    s = []

    # Обложка
    cover_title = ParagraphStyle("ct", fontName="Head", fontSize=31, leading=38, textColor=colors.white)
    cover_sub = ParagraphStyle("cs", fontName="Body", fontSize=13, leading=19, textColor=colors.white)
    cover_txt = ParagraphStyle("cx", fontName="Body", fontSize=9, leading=13.5, textColor=colors.white)
    s += [Spacer(1, 38 * mm), Paragraph("РУКОВОДСТВО<br/>ПОЛЬЗОВАТЕЛЯ", cover_title), Spacer(1, 6 * mm),
          Paragraph("Рекомендации закупок для аптечной сети: импорт данных, расчёт потребности, "
                    "подбор поставщиков, заказы поставщикам, отчёты и настройки", cover_sub),
          Spacer(1, 30 * mm)]
    who = [
        [P("ДЛЯ КОГО", "cellb"), P("Менеджеры по закупкам и наблюдатели, в том числе без опыта в закупках", "cell")],
        [P("ГДЕ РАБОТАЕТ", "cellb"), P("Веб-приложение: открывается в браузере на компьютере или телефоне", "cell")],
        [P("РЕДАКЦИЯ", "cellb"), P(f"от {date.today():%d.%m.%Y}", "cell")],
    ]
    card = Table(who, colWidths=[0.27 * (CONTENT_W - 8 * mm), 0.73 * (CONTENT_W - 8 * mm)])
    card.setStyle(TableStyle([
        ("BACKGROUND", (0, 0), (-1, -1), colors.white),
        ("LINEBEFORE", (0, 0), (0, -1), 3, BRAND_LIGHT),
        ("LINEBELOW", (0, 0), (-1, -2), 0.4, LINE),
        ("VALIGN", (0, 0), (-1, -1), "MIDDLE"),
        ("LEFTPADDING", (0, 0), (-1, -1), 9), ("RIGHTPADDING", (0, 0), (-1, -1), 9),
        ("TOPPADDING", (0, 0), (-1, -1), 6.5), ("BOTTOMPADDING", (0, 0), (-1, -1), 6.5),
    ]))
    s += [card, Spacer(1, 7 * mm)]
    s.append(Paragraph("На каждой странице программы есть строка «Как пользоваться» с кратким описанием. Это "
                       "руководство собирает те же подсказки в одном месте и дополняет их порядком работы, "
                       "подробным описанием настроек, формулами и ответами на частые вопросы.", cover_txt))
    s += [NextPageTemplate("main"), PageBreak()]

    # Оглавление
    s.append(Paragraph("Содержание", ParagraphStyle("toc_h", parent=st["h1"])))
    s += [Bar(), Spacer(1, 4 * mm)]
    toc = TableOfContents()
    toc.levelStyles = [
        ParagraphStyle("t0", fontName="Medium", fontSize=9.8, leading=15, leftIndent=0, spaceBefore=4,
                       textColor=BRAND_DARK),
        ParagraphStyle("t1", fontName="Body", fontSize=8.9, leading=12.6, leftIndent=12, textColor=INK),
    ]
    toc.dotsMinLevel = 0
    s += [toc, PageBreak()]

    # 1
    s += H1("1. Назначение системы и роли")
    s.append(P("Помощник закупок рассчитывает, сколько товара нужно закупить в каждую аптеку на выбранный период. "
               "Расчёт опирается на историю продаж, текущие остатки, резервы, товар в пути, сроки поставки и "
               "годности, сезонность и кратность упаковки. Для каждой рекомендации подбирается поставщик по "
               "прайс-листам, а из рекомендаций формируются документы «Заказ поставщику», которые можно "
               "отправить по почте или через ЭДО."))
    s.append(P("Данные разных организаций полностью разделены: пользователь видит только свою организацию. "
               "Действия пользователей записываются в журнал."))
    s += H2("1.1. Роли пользователей")
    s.append(table([
        ["Роль", "Что доступно"],
        ["Администратор", "Полный доступ к данным своей организации, учётные записи пользователей и общие "
                          "настройки системы"],
        ["Менеджер", "Изменение справочников и данных, импорт, настройки организации, запуск анализа, подбор "
                     "поставщиков, заказы поставщикам, решения по аномалиям"],
        ["Наблюдатель", "Только просмотр: все страницы и отчёты видны, кнопки изменения недоступны"],
    ], [0.22, 0.78], first_bold=True))
    s += H2("1.2. Порядок работы в целом")
    s += bullets([
        "Загрузить справочники, остатки, движения и прайсы поставщиков (страница «Настройки» → «Импорт данных»).",
        "Запустить «Анализ рекомендаций» на нужный период закупки.",
        "Проверить рекомендации: формулу расчёта, выбранного поставщика, при необходимости поправить количество.",
        "Сформировать «Заказы поставщикам», отправить их и отслеживать до получения.",
        "Регулярно смотреть отчёты ABC/XYZ, «Аномальные продажи» и «Сезонность».",
    ], numbered=True)

    # 2
    s += H1("2. Вход и интерфейс")
    s += H2("2.1. Вход в систему")
    s.append(P("Откройте адрес системы в браузере, введите логин "
               "или e-mail и пароль. Учётную запись создаёт администратор. Сеанс действует 12 часов. Если "
               "администратор завершил сеанс или заблокировал пользователя, система попросит войти снова."))
    s += H2("2.2. Меню и разделы")
    s.append(table([
        ["Раздел меню", "Страницы"],
        ["Анализ рекомендаций", "Запуск расчёта и итог по филиалам"],
        ["Данные", "Товары, Движения, Остатки, Рекомендации"],
        ["Закупки", "Поставщики, Цены поставщиков, Заказы поставщикам, Печатные формы"],
        ["Отчёты", "ABC/XYZ-анализ, Аномальные продажи, Сезонность, Методика расчёта"],
        ["Справочники", "Группы товаров, Категории товаров, Филиалы, Единицы измерения"],
        ["Настройки", "Импорт данных и параметры расчёта организации"],
    ], [0.28, 0.72], first_bold=True))
    s += H2("2.3. Подсказки «Как пользоваться»")
    s.append(P("Под заголовком каждой страницы находится строка подсказки. По ссылке «подробнее» раскрывается "
               "список шагов, «свернуть» прячет его обратно."))
    s.append(shot("17-hint.png", "Рис. 1. Раскрытая подсказка на странице «Рекомендации»"))
    s += H2("2.4. Списки и таблицы")
    s += bullets([
        "Щелчок по заголовку колонки меняет сортировку, стрелка показывает направление.",
        "Двойной щелчок по строке открывает карточку записи.",
        "Строки выделяются щелчком, диапазон — с клавишей Shift. «Удалить» удаляет выделенные строки после "
        "подтверждения.",
        "Кнопки First / Previous / Next / Last внизу листают страницы.",
    ])
    s += H2("2.5. Тема оформления и телефон")
    s.append(P("Внизу бокового меню переключается тема: «Светлая», «Тёмная» или «Авто» (как в операционной системе). "
               "Выбор запоминается в браузере. Печатные формы всегда печатаются в светлом оформлении."))
    s.append(P("На телефоне меню сворачивается в кнопку с тремя полосками, а фильтры и плитки выстраиваются в "
               "столбец. Широкие таблицы прокручиваются по горизонтали."))
    s.append(shot("30-mobile.png", "Рис. 2. «Заказы поставщикам» на экране телефона", max_h=105 * mm))

    # 3
    s += H1("3. Быстрый старт")
    s.append(P("Минимальный путь от загрузки данных до отправленного заказа."))
    s += bullets([
        "«Настройки» → «Импорт данных»: выберите файл пакета, выгруженный из учётной системы, нажмите «Проверить "
        "файл», затем «Загрузить файл».",
        "«Анализ рекомендаций»: отметьте филиалы, выберите период закупки (например, «Месяц») и нажмите "
        "«Анализировать».",
        "Проверьте итог «Закупки в разрезе филиалов» и откройте «Формула» у нескольких позиций.",
        "«Рекомендации»: при необходимости поменяйте поставщика щелчком по колонке «Поставщик» и нажмите "
        "«Создать заказы».",
        "«Заказы поставщикам»: откройте черновик, проверьте строки, нажмите «Отправить поставщику».",
        "Когда товар пришёл, нажмите «Принять» в карточке заказа и отметьте «Добавить полученное в остатки филиала».",
    ], numbered=True)

    # 4
    s += H1("4. Импорт данных")
    s.append(P("Все справочники и регистры загружаются одним блоком «Импорт данных» на странице «Настройки». "
               "Можно передать всё одним файлом — пакетом обмена в формате JSON, XML "
               "или ZIP с CSV-файлами. Ссылки на образцы файлов находятся в заголовке блока."))
    s.append(shot("15-import.png", "Рис. 3. Блок «Импорт данных» на странице «Настройки»"))
    s += H2("4.1. Источник и кнопки")
    s.append(table([
        ["Элемент", "Назначение"],
        ["Источник", "«Файл» — один пакет; «Каталог» — все файлы по маскам из папки, каждый пакет загружается "
                     "отдельно в порядке имён"],
        ["Маски файлов", "По умолчанию *.json;*.xml;*.zip;*.csv"],
        ["После загрузки", "Оставить файлы, перенести в подпапки processed / error или удалить"],
        ["Режим по умолчанию", "Используется, если режим не указан в самом файле (см. 4.2)"],
        ["Загружаемые разделы", "Отключённые разделы пропускаются, даже если они есть в файле. Разделы, которых нет "
                                "в файле, не изменяются"],
        ["Расписание", "Автоматическая загрузка из источника. «Не загружать повторно неизменённые файлы» пропускает "
                       "файлы с прежними размером и временем изменения"],
        ["Проверить источник / Проверить файл", "Полная загрузка в транзакции с откатом: данные не меняются, "
                                                "результат показывает, сколько записей будет записано и удалено"],
        ["Загрузить сейчас / Загрузить файл", "Реальная загрузка из источника или выбранного на компьютере файла "
                                              "(до 100 МБ)"],
    ], [0.3, 0.7], first_bold=True))
    s += H2("4.2. Режимы загрузки")
    s.append(table([
        ["Режим", "Что происходит"],
        ["Замена раздела (Full)", "Данные раздела полностью заменяются записями файла, пустой список очищает раздел. "
                                  "Для цен поставщиков заменяются цены только тех поставщиков, что есть в файле"],
        ["Слияние (Merge)", "Записи с теми же Id заменяются, новые добавляются, остальные остаются; Id из списка "
                            "delete удаляются"],
        ["За период (Period)", "Только для движений: удаляются движения за даты from–to (при необходимости только "
                               "указанных филиалов), затем записываются движения файла"],
    ], [0.27, 0.73], first_bold=True))
    s += H2("4.3. Разделы пакета")
    s.append(table([
        ["Раздел", "Обязательные поля", "Основные поля"],
        ["units — единицы", "Id", "Code, Name, ShortName"],
        ["branches — филиалы", "Id", "Code, Name, Address, IsActive, Gln"],
        ["productGroups — группы", "Id", "Code, Name, ParentId, SortOrder"],
        ["productCategories — категории", "Id", "Code, Name, Description"],
        ["products — товары", "Id", "Name, DeliveryDays, StorageLife, UnitId, PurchaseUnitId, PurchaseUnitRatio, "
                                    "MinPurchaseQuantity, GroupId, CategoryId, Price"],
        ["suppliers — поставщики", "Name", "Id, Code, Inn, Kpp, Priority, DeliveryDays, MinOrderAmount, Phone, Email, "
                                          "Gln, OrderChannel (Email / Edi / Manual)"],
        ["supplierPrices — цены", "SupplierId, ProductId, Price", "SupplierProductCode, MinQuantity, Multiplicity, "
                                                                 "Available, DeliveryDays, ValidFrom, ValidTo"],
        ["stocks — остатки", "ProductId", "BranchId, Quantity, Reserve, Transit"],
        ["flows — движения", "Date, ProductId", "BranchId, QuantityIncome, QuantityOutcome, ReserveIncome, "
                                               "ReserveOutcome"],
    ], [0.27, 0.22, 0.51], first_bold=True))
    s.append(P("Имена разделов и полей не зависят от регистра, подчёркиваний и дефисов. Числа принимаются с точкой "
               "или запятой, даты — в форматах ГГГГ-ММ-ДД, ДД.ММ.ГГГГ и ГГГГММДД. CSV-файл содержит один раздел, "
               "который определяется по имени файла (products.csv, товары.csv, flows.csv и т. п.). Разделитель и "
               "кодировка (UTF-8 или Windows-1251) определяются автоматически."))
    s.append(note("Ошибка в данных (неверное число или дата, пустое обязательное поле) останавливает загрузку всего "
                  "пакета, прежние данные не меняются. В результате указаны раздел, файл, номер записи и поле. "
                  "Ссылки на отсутствующие группы, товары или филиалы загрузку не останавливают, о них выводится "
                  "предупреждение.", "warn"))
    s.append(P("Таблица «Последние загрузки» под блоком показывает время, способ запуска, файлы и результат. Все "
               "загрузки записываются в журнал действий."))

    # 5
    s += H1("5. Справочники")
    s += H2("5.1. Группы товаров")
    s.append(P("Иерархия групп любой глубины. Товар относится к одной группе, а фильтр и анализ по группе "
               "учитывают все её подгруппы."))
    s += bullets([
        "Щелчок по стрелке раскрывает или сворачивает группу, поиск отбирает группы по названию.",
        "«Добавить группу» создаёт группу верхнего уровня. Чтобы создать вложенную, выделите группу и нажмите "
        "«Добавить подгруппу».",
        "Двойной щелчок открывает карточку: название, код, порядок и родительская группа.",
        "При удалении группы её подгруппы и товары переходят к родительской группе.",
    ])
    s.append(shot("16-groups.png", "Рис. 4. Иерархия групп товаров"))
    s += H2("5.2. Категории товаров")
    s.append(P("Плоский классификатор, например «Рецептурные», «Безрецептурные», «ЖНВЛП». Категорию товару назначают "
               "в его карточке, а по категориям фильтруются анализ закупок и отчёты. После удаления категории "
               "у её товаров поле категории очищается."))
    s += H2("5.3. Товары")
    s.append(P("Справочник товаров организации. Поиск идёт по названию, отбор — по группе (включая подгруппы) и "
               "категории. В карточке товара заполняются поля, которые использует расчёт:"))
    s.append(table([
        ["Поле", "Где используется"],
        ["Срок доставки, дней", "Страховой запас и точка заказа"],
        ["Срок годности, дней", "Ограничение: не закупать больше, чем продастся за срок хранения"],
        ["Единица закупки и коэффициент", "Округление количества до целых упаковок (кратность k)"],
        ["Минимальная закупка", "Обязательный минимум Qmin"],
        ["Цена", "ABC-анализ по выручке"],
    ], [0.35, 0.65], first_bold=True))
    s += H2("5.4. Филиалы и единицы измерения")
    s.append(P("<b>Филиалы</b> — аптеки организации. Флажок «Участвует в анализе закупок» определяет, попадёт ли филиал "
               "в расчёт по умолчанию. Поле GLN нужно для ЭДО. <b>Единицы измерения</b> содержат сокращение, "
               "которое выводится рядом с количеством, и код ОКЕИ. Обязательные записи «Основной» филиал и «шт.» "
               "восстанавливаются автоматически."))

    # 6
    s += H1("6. Движения и остатки")
    s += H2("6.1. Движения")
    s.append(P("Продажи, поступления и резервы по датам. <b>Расход</b> — это продажи, по ним считаются спрос, аномалии, "
               "ABC/XYZ и сезонность. Выберите товар и филиал, чтобы посмотреть историю. Обычно движения приходят "
               "из учётной системы по расписанию в режиме «За период», но запись можно добавить и вручную."))
    s += H2("6.2. Остатки")
    s.append(P("Текущий остаток, резерв и товар в пути по каждому товару и филиалу. В расчёте закупки используется "
               "свободный остаток (количество минус резерв) плюс товар в пути. Откуда брать товар в пути — из "
               "остатков учётной системы или из заказов поставщикам — задаётся в «Настройки» → «Учёт товара в пути»."))

    # 7
    s += H1("7. Анализ рекомендаций")
    s.append(P("Главная страница расчёта. Запускать анализ могут менеджеры и администраторы."))
    s += H2("7.1. Параметры анализа")
    s += bullets([
        "<b>Филиалы</b> — «Все активные» или отдельные аптеки.",
        "<b>Период анализа истории</b> — сколько последних дней продаж учитывать (по умолчанию 90).",
        "<b>Период закупки</b> — Неделя, Месяц, Квартал, Полгода, Год или «Свой период», плюс дата начала закупки.",
        "<b>Группы товаров</b> и <b>Категории</b> — если выбраны, пересчитываются только эти товары, а рекомендации "
        "по остальным сохраняются.",
        "Нажмите «Анализировать». Строка состояния «Рекомендации доступны» показывает число позиций и периоды "
        "последнего расчёта.",
    ])
    s.append(shot("01-analysis.png", "Рис. 5. Параметры анализа"))
    s += H2("7.2. Результат расчёта")
    s.append(P("Таблица «Закупки в разрезе филиалов» показывает по каждой аптеке число позиций, расчётную "
               "потребность, количество к закупке, позиции по обязательному минимуму, сумму по ценам выбранных "
               "поставщиков и число позиций без поставщика. «Показать» отбирает рекомендации филиала в списке ниже."))
    s.append(shot("02-analysis-result.png", "Рис. 6. Итоги по филиалам и список рекомендаций"))
    s.append(note("Если к системе подключена ИИ-модель и она доступна, она получает все промежуточные значения и может "
                  "скорректировать итог с обоснованием. Если модель недоступна, рекомендации считаются по формулам, "
                  "а в журнал пишется предупреждение."))

    # 8
    s += H1("8. Рекомендации")
    s.append(P("Список рассчитанных рекомендаций с ручной правкой. Фильтры: товар, филиал, группа, поставщик, заказ "
               "(оформлено / не оформлено) и категория."))
    s.append(shot("03-recommendations.png", "Рис. 7. Список рекомендаций"))
    s += H2("8.1. Работа со списком")
    s += bullets([
        "Двойной щелчок по строке открывает карточку, где можно изменить количество или причину. Ручное изменение "
        "фиксируется в расчёте отдельным шагом. «Добавить» создаёт рекомендацию вручную.",
        "Колонка «Поставщик» показывает выбранного поставщика, цену, сумму и способ выбора (Автоподбор, Вручную, "
        "Закреплён). Отметка «дороже» означает, что есть предложение дешевле.",
        "Чтобы назначить поставщика сразу нескольким позициям, выделите строки и выберите поставщика в панели "
        "«Поставщик для выбранных». Флажок «закрепить» закрепляет его за товарами.",
        "«Подобрать поставщиков» пересчитывает выбор по алгоритму из настроек. Ручной выбор и закрепления "
        "сохраняются.",
        "«Создать заказы» формирует документы «Заказ поставщику» по выделенным строкам или по всем строкам фильтра. "
        "Номер заказа появляется под поставщиком.",
    ])
    s += H2("8.2. Формула расчёта")
    s.append(P("Кнопка «Формула» открывает пошаговый расчёт конкретной рекомендации: исходные данные (периоды, "
               "продажи, остатки, резерв, товар в пути, сроки, коэффициент сервиса), формулы каждого шага с "
               "подставленными значениями и итог. Кто видит кнопку, задаёт настройка «Кто видит расчёт "
               "рекомендаций»."))
    s.append(shot("04-formula.png", "Рис. 8. Окно «Как рассчитана рекомендация»"))
    s += H2("8.3. Выбор поставщика")
    s.append(P("Щелчок по колонке «Поставщик» открывает сравнение предложений: цена, количество к заказу с учётом "
               "партии и кратности, сумма, срок поставки, отметки «Лучшая цена» и «Выбран». Вверху показано, почему "
               "алгоритм выбрал этого поставщика. Выберите другую строку и нажмите «Выбрать» или включите «Закрепить "
               "поставщика за товаром» (для филиала или для всех филиалов). «Автоподбор» возвращает выбор алгоритма."))
    s.append(shot("05-offers.png", "Рис. 9. Сравнение предложений поставщиков"))

    # 9
    s += H1("9. Поставщики и цены")
    s += H2("9.1. Поставщики")
    s.append(P("Справочник поставщиков. Плитки сверху показывают число поставщиков, действующих цен, позиций в закупке и "
               "её сумму."))
    s.append(table([
        ["Поле", "Смысл"],
        ["Приоритет", "0 — обычный, 1 — главный, 2 — следующий и т. д. Используется алгоритмом подбора"],
        ["Срок поставки", "Берётся, если в прайсе не указан свой срок"],
        ["Минимальная сумма заказа", "Заказ ниже неё помечается в печатных формах"],
        ["E-mail, GLN, канал заказа", "Куда и как отправлять заказы: Электронная почта, ЭДО или вручную"],
        ["Активен", "Неактивный поставщик не участвует в подборе. Поставщика, выбранного в рекомендациях, удалить "
                    "нельзя — сделайте его неактивным"],
    ], [0.3, 0.7], first_bold=True))
    s.append(shot("06-suppliers.png", "Рис. 10. Справочник поставщиков"))
    s += H2("9.2. Цены поставщиков")
    s.append(P("Прайс-листы. Цена указывается за базовую единицу товара. Минимальная партия и кратность учитываются при "
               "подборе, если это включено в настройках. Статус цены: «Действует», «Истекла» или «Будущая». Если "
               "выбрать товар, внизу появится сравнение предложений всех поставщиков и блок «Закрепления»."))
    s.append(shot("07-prices.png", "Рис. 11. Цены поставщиков"))
    s.append(note("Прайсы удобно загружать импортом (раздел supplierPrices). В режиме «Замена раздела» прайс одного "
                  "поставщика заменяет только его цены и не трогает цены остальных."))
    s += H2("9.3. Алгоритмы подбора поставщика")
    s.append(P("Порядок выбора: ручной выбор в рекомендации → поставщик, закреплённый за товаром → алгоритм из "
               "«Настройки» → «Подбор поставщиков»."))
    s.append(table([
        ["Алгоритм", "Правило"],
        ["По приоритету поставщика", "Наивысший приоритет (1), при равенстве — меньшая цена"],
        ["По минимальной цене", "Минимальная цена за базовую единицу"],
        ["Приоритет с допуском по цене", "Приоритетный поставщик, если его цена не выше минимальной больше чем на "
                                         "допуск (по умолчанию 5 %), иначе — самый дешёвый"],
        ["По сроку поставки", "Наименьший срок, при равенстве — меньшая цена"],
        ["Взвешенная оценка", "Минимум S = wц·Ц/Цmin + wс·(С+1)/(Сmin+1) + wп·Р/Рmin"],
    ], [0.33, 0.67], first_bold=True))

    # 10
    s += H1("10. Печатные формы закупок")
    s.append(P("Предварительные печатные формы по текущим рекомендациям. Задайте отбор (филиал, группа, поставщик) и "
               "нажмите «Сформировать». Плитки показывают число позиций, сумму, переплату к лучшим ценам и позиции "
               "без поставщика."))
    s.append(table([
        ["Форма", "Содержание"],
        ["Заказы поставщикам", "Отдельный лист на каждого поставщика с реквизитами, артикулами и итогом. Кнопка "
                               "«Заказ» в строке поставщика открывает заказ только ему"],
        ["Сводная ведомость", "Итоги по поставщикам и филиалам"],
        ["Анализ закупок", "Лучшая цена, переплата и причина выбора по каждой позиции"],
        ["CSV", "Выгрузка таблицы в файл"],
    ], [0.28, 0.72], first_bold=True))
    s.append(shot("09-forms.png", "Рис. 12. Печатные формы закупок"))
    s.append(P("Формы открываются в новой вкладке, печать — кнопкой «Печать» или Ctrl+P, там же можно сохранить PDF. "
               "Кнопка «Создать заказы по отбору» оформляет настоящие документы «Заказ поставщику» с номером и "
               "статусом."))

    # 11
    s += H1("11. Заказы поставщикам")
    s.append(P("Документы «Заказ поставщику»: формирование из рекомендаций, отправка, учёт товара в пути и приёмка. "
               "Плитки статусов сверху показывают число и сумму заказов. Щелчок по плитке включает отбор по статусу."))
    s.append(shot("08-orders.png", "Рис. 13. Список заказов поставщикам"))
    s += H2("11.1. Создание заказов")
    s.append(P("«Создать из рекомендаций» (или «Создать заказы» на странице «Рекомендации») собирает рекомендации с "
               "выбранным поставщиком в черновики: один заказ на пару «поставщик + филиал». Рекомендации, уже "
               "попавшие в заказ, повторно не берутся. «Новый заказ» создаёт пустой черновик вручную."))
    s += H2("11.2. Статусы")
    s.append(table([
        ["Статус", "Значение", "Что можно делать"],
        ["Черновик", "Заказ подготовлен, поставщику не отправлен", "Менять строки, количество, цену, удалять заказ"],
        ["Отправлен", "Передан поставщику", "Учитывается как товар в пути; перевести в «В пути» или принять"],
        ["В пути", "Поставщик подтвердил и отгрузил", "Учитывается как товар в пути; принять"],
        ["Получен", "Товар принят, заказ закрыт", "Только просмотр; недопоставка видна в колонке «Получено»"],
        ["Отменён", "Заказ не нужен", "Вернуть в черновик"],
    ], [0.15, 0.4, 0.45], first_bold=True))
    s.append(P("Красная отметка «просрочен» означает, что ожидаемая дата поставки прошла, а заказ ещё не получен."))
    s += H2("11.3. Карточка заказа")
    s.append(shot("10-order-card.png", "Рис. 14. Карточка заказа в статусе «Черновик»"))
    s += bullets([
        "В черновике меняются количество, цена и комментарий строк. Изменения сохраняются кнопкой «Сохранить».",
        "Блок «Итого» содержит кнопки PDF (открывается для печати), Excel и XML (ЭДО) — файлы скачиваются.",
        "«Отметить отправленным» — если заказ передан по телефону или в личном кабинете поставщика.",
        "«Отменить» и «Удалить» доступны до получения заказа.",
    ])
    s += H2("11.4. Отправка поставщику")
    s.append(P("«Отправить поставщику» открывает окно с двумя каналами:"))
    s += bullets([
        "<b>Электронная почта</b> — адрес, копия, тема и текст письма заполняются по шаблону организации. Вложения: "
        "PDF, Excel и при желании XML ORDERS. Письмо уходит через почтовый сервер, который настраивает администратор.",
        "<b>ЭДО (XML)</b> — файл ORDERS записывается в папку обмена организации, откуда его забирает оператор ЭДО. "
        "Нужны GLN организации, филиала и поставщика.",
    ])
    s.append(shot("11-send.png", "Рис. 15. Отправка заказа по электронной почте"))
    s.append(P("После отправки заказ получает статус «Отправлен» и учитывается в расчёте потребности как товар в пути, "
               "если источник товара в пути в настройках учитывает заказы."))
    s += H2("11.5. Приёмка")
    s.append(P("«Принять» открывает окно с фактическим количеством по строкам. Заказ закрывается статусом «Получен», "
               "а недопоставка больше не считается товаром в пути — для допоставки создайте новый заказ. Флажок "
               "«Добавить полученное в остатки филиала» сразу увеличивает остаток."))

    # 12
    s += H1("12. Отчёты")
    s += H2("12.1. ABC/XYZ-анализ")
    s.append(P("Классификация товаров по вкладу в продажи (ABC) и стабильности спроса (XYZ). Задайте период, при "
               "необходимости филиал, группу и категорию и нажмите «Сформировать». Критерий ABC — количество, "
               "выручка или частота продаж; периоды XYZ — недели или месяцы. Границы классов можно изменить для "
               "одного отчёта, значения по умолчанию задаются в настройках."))
    s.append(shot("12-abcxyz.png", "Рис. 16. Матрица ABC/XYZ и рекомендации по управлению"))
    s += bullets([
        "Щелчок по ячейке матрицы отбирает товары этого класса в таблице.",
        "Флажок «Исключать аномальные продажи» убирает разовые всплески, чтобы они не искажали классы.",
        "Справа выводятся рекомендации по управлению для каждого класса, «Выгрузить CSV» сохраняет таблицу.",
    ])
    s += H2("12.2. Аномальные продажи")
    s.append(P("Разовые всплески (оптовая покупка, акция, ошибка учёта) искажают прогноз и классы ABC/XYZ. Система "
               "находит такие дни автоматически и в расчётах заменяет их продажи верхней границей нормы. В таблице "
               "видны продажи дня, медиана, граница U, учтённое количество, оценка отклонения и статус."))
    s.append(shot("13-anomalies.png", "Рис. 17. Аномальные продажи"))
    s += bullets([
        "«Исключить» заменяет продажи дня границей нормы, «Учитывать» оставляет их как обычные. Ручное решение "
        "важнее автоматического.",
        "Щелчок по названию товара открывает график дневных продаж с отмеченными аномалиями.",
        "Решения действуют при следующем анализе рекомендаций и в отчёте ABC/XYZ.",
    ])
    s += H2("12.3. Сезонность")
    s.append(P("Месячные индексы сезонности Kмес, которые используются в прогнозе. Индекс 1,00 — средний месяц; 1,40 "
               "в январе значит, что в январе продаётся на 40 % больше среднего, 0,65 — на 35 % меньше. Красный "
               "цвет — месяцы повышенного спроса, синий — пониженного. Если у товара мало истории, берётся профиль "
               "его группы (колонка «Источник»). При наведении на ячейку видны исходный индекс до сглаживания и "
               "продажи месяца."))
    s.append(shot("14-seasonality.png", "Рис. 18. Индексы сезонности по товарам"))
    s += H2("12.4. Методика расчёта")
    s.append(P("Справочная страница со всеми формулами, в скобках подставлены текущие параметры организации. "
               "Краткое изложение — в разделе 14 этого руководства."))

    # 13
    s += H1("13. Настройки организации")
    s.append(P("Страница «Настройки» определяет, как система считает закупку, выбирает поставщиков, оформляет "
               "заказы и загружает данные. Настройки общие для всех пользователей организации. Изменять их могут "
               "менеджеры и администраторы, наблюдатель видит значения, но поменять не может.", "lead"))
    s += bullets([
        "Поменяйте значения и нажмите «Сохранить» внизу страницы. «Отменить» возвращает последние сохранённые "
        "значения.",
        "Новые параметры действуют со следующего запуска «Анализа рекомендаций». Уже рассчитанные рекомендации "
        "не меняются, пока анализ не запущен снова.",
        "Меняйте по одной настройке за раз и сравнивайте результат анализа. Так проще понять, к чему привело "
        "изменение.",
    ])
    s.append(note("Значения по умолчанию подобраны для типичной аптечной сети. Если вы только начинаете работать "
                  "с системой, оставьте их как есть и возвращайтесь к настройкам, когда появятся вопросы к "
                  "результатам расчёта."))

    s += H2("13.1. Основные понятия")
    s.append(P("Несколько терминов, которые встречаются в настройках. Их достаточно, чтобы уверенно работать "
               "со страницей."))
    s.append(table([
        ["Понятие", "Что это значит"],
        ["Спрос", "Сколько товара покупатели берут за день. Система оценивает его по истории продаж"],
        ["Период анализа", "Отрезок прошлого, по продажам которого оценивается спрос, например последние 90 дней"],
        ["Период закупки", "Отрезок будущего, на который закупается товар, например следующий месяц"],
        ["Страховой запас", "Небольшой запас сверх прогноза на случай, если продажи окажутся выше обычного или "
                            "поставка задержится"],
        ["Уровень сервиса", "Желаемая вероятность того, что товар не закончится до следующей поставки"],
        ["Товар в пути", "Товар, который уже заказан или отгружен, но ещё не пришёл в аптеку"],
        ["Аномальная продажа", "Разовый всплеск продаж, нехарактерный для товара: оптовая покупка, акция, "
                               "ошибка учёта"],
        ["Сезонность", "Регулярные колебания спроса по месяцам: средства от простуды зимой, солнцезащитные — летом"],
        ["Приоритет поставщика", "Порядковое предпочтение поставщика: 1 — основной, 2 — запасной и т. д."],
        ["Кратность", "Товар продаётся поставщиком только целыми упаковками или коробками, например по 10 штук"],
        ["ЭДО", "Электронный документооборот: заказ уходит поставщику файлом через оператора (Контур, СБИС и др.)"],
        ["GLN", "13-значный код участника ЭДО. Есть у организации, у каждой аптеки и у поставщика"],
    ], [0.26, 0.74], first_bold=True))

    s += H2("13.2. Анализ закупок")
    s.append(P("Главные параметры расчёта: на какой истории оценивать спрос, на какой срок закупать и сколько "
               "держать в запасе."))
    s.append(shot("40-set-analysis.png", "Рис. 19. Блок «Анализ закупок»", max_h=70 * mm))
    s.append(table([
        ["Настройка", "Что означает", "По умолчанию и совет"],
        ["Период анализа истории, дней", "За сколько последних дней система смотрит продажи, чтобы понять, сколько "
                                         "товара обычно покупают. Короткий период быстрее замечает рост или спад, "
                                         "но сильнее зависит от случайностей. Длинный период сглаживает колебания",
         "90 дней. Обычно подходят 60–180 дней. Допустимо от 7 до 1098"],
        ["Период закупки по умолчанию", "На какой срок вперёд рассчитывать закупку: неделя, месяц, квартал, полгода "
                                        "или год. Значение подставляется на странице анализа, там его можно "
                                        "поменять перед расчётом", "Месяц. Выберите срок, с которым вы обычно "
                                                                   "заказываете товар"],
        ["Уровень сервиса", "Насколько надёжно товар должен быть в наличии. Чем выше уровень, тем больше страховой "
                            "запас: реже бывает «нет в наличии», но больше денег лежит в остатках",
         "95 %. 90 % — если важна экономия, 98–99 % — если отсутствие товара недопустимо"],
        ["Кто видит расчёт рекомендаций", "Кому показывать кнопку «Формула» с пошаговым расчётом: всем "
                                          "пользователям или только менеджерам и администраторам",
         "Все пользователи организации"],
    ], [0.24, 0.48, 0.28], first_bold=True))
    s.append(example("За 90 дней аптека продала 900 упаковок, то есть в среднем 10 в день. На месяц (31 день) "
                     "нужно около 310 упаковок. При уровне сервиса 95 % система добавит небольшой страховой запас и "
                     "вычтет то, что уже есть на полке и в пути."))

    s += H2("13.3. Аномальные продажи")
    s.append(P("Иногда товар продаётся в один день в десятки раз больше обычного: клиника купила коробку "
               "бинтов, прошла акция или в учёте ошиблись. Если такой день не убрать, система решит, что спрос "
               "вырос, и предложит закупить слишком много. Этот блок отвечает за поиск таких дней."))
    s.append(shot("41-set-anomalies.png", "Рис. 20. Блок «Аномальные продажи»", max_h=70 * mm))
    s.append(table([
        ["Настройка", "Что означает", "По умолчанию и совет"],
        ["Автоматически выявлять и исключать", "Система сама ищет подозрительные дни и не даёт им завышать "
                                               "прогноз. Если выключить, учитываются только решения, принятые "
                                               "вручную на странице «Аномальные продажи»", "Включено"],
        ["Порог отклонения p", "Насколько день должен выделяться на фоне обычных продаж, чтобы считаться "
                               "аномальным. Чем больше число, тем реже срабатывает проверка",
         "3,5. Значение 3 находит больше всплесков, 5 — только очень резкие"],
        ["Минимальная кратность m", "Во сколько раз продажи дня должны превышать обычный день (медиану). Защищает "
                                    "товары с малыми продажами: если обычно продают 1 упаковку, то 2 упаковки — "
                                    "ещё не аномалия", "2. Увеличьте до 3, если система отмечает слишком много "
                                                       "дней"],
        ["Минимум дней с продажами", "Сколько дней с продажами нужно, чтобы проверка вообще выполнялась. У нового "
                                     "товара истории мало, и любой день может показаться необычным",
         "8 дней"],
        ["Чем заменять аномалию", "Какое количество подставить в расчёт вместо всплеска: верхнюю границу нормы "
                                  "(день остаётся высоким, но правдоподобным) или медиану (обычный день)",
         "Верхней границей нормы. Медиана — если всплески почти всегда ошибочные"],
        ["Исключать аномалии в ABC/XYZ-анализе", "Убирать всплески и при построении отчёта ABC/XYZ, чтобы разовая "
                                                 "оптовая продажа не переводила товар в более высокий класс",
         "Включено. В самом отчёте флажок можно снять"],
    ], [0.24, 0.48, 0.28], first_bold=True))
    s.append(note("Решения «Исключить» и «Учитывать», принятые вручную на странице «Аномальные продажи», действуют "
                  "всегда, даже если автоматическое выявление выключено."))

    s += H2("13.4. ABC/XYZ-анализ")
    s.append(P("Значения по умолчанию для отчёта «ABC/XYZ-анализ». <b>ABC</b> делит товары по вкладу в продажи: "
               "A — небольшая группа товаров, которая даёт основную часть продаж, B — средние, C — остальные. "
               "<b>XYZ</b> показывает, насколько ровно продаётся товар: X — стабильно, Y — с колебаниями, "
               "Z — нерегулярно. В самом отчёте любые значения можно поменять для одного построения."))
    s.append(shot("42-set-abcxyz.png", "Рис. 21. Блок «ABC/XYZ-анализ»", max_h=55 * mm))
    s.append(table([
        ["Настройка", "Что означает", "По умолчанию и совет"],
        ["Период анализа, дней", "За какой срок брать продажи для отчёта", "365 дней: целый год учитывает все "
                                                                          "сезоны"],
        ["Критерий ABC", "По чему сравнивать вклад товара: количество проданных единиц, выручка (цена × "
                         "количество) или частота продаж (в скольких днях товар покупали)",
         "Количество продаж. Выручка — для финансовой оценки, частота — для решений об ассортименте"],
        ["Периоды XYZ", "Какими отрезками сравнивать продажи для оценки стабильности: месяцами или неделями",
         "Месяцы. Недели подходят для товаров, которые продаются каждый день"],
        ["Граница A, % накопленной доли", "Товары, которые вместе дают первые A % продаж, попадают в класс A",
         "80 %"],
        ["Граница B, %", "Следующие товары до B % продаж попадают в класс B, остальные — в C", "95 %"],
        ["Граница X, % вариации", "Насколько продажи по периодам могут отклоняться от среднего, чтобы товар считался "
                                  "стабильным (класс X)", "10 %"],
        ["Граница Y, %", "До этого отклонения товар относится к классу Y, при большем — к Z", "25 %"],
    ], [0.24, 0.48, 0.28], first_bold=True))
    s.append(example("Товар продаётся по 100, 95 и 105 упаковок в месяц. Колебания около 5 %, это класс X: "
                     "запас можно держать небольшим. Если продажи 20, 150 и 40, колебания больше 25 %, это "
                     "класс Z: товар лучше заказывать под потребность."))

    s += H2("13.5. Подбор поставщиков")
    s.append(P("Как система выбирает, у кого покупать каждую позицию, если один товар есть в прайсах нескольких "
               "поставщиков. Порядок выбора: сначала ручной выбор в рекомендации, затем поставщик, закреплённый "
               "за товаром, и только потом алгоритм из этого блока."))
    s.append(shot("43-set-suppliers.png", "Рис. 22. Блок «Подбор поставщиков»", max_h=65 * mm))
    s.append(table([
        ["Настройка", "Что означает", "По умолчанию и совет"],
        ["Алгоритм выбора", "Правило выбора поставщика: по приоритету, по минимальной цене, приоритет с допуском "
                            "по цене, по сроку поставки или взвешенная оценка. Подробнее — в разделе 9.3",
         "Приоритет с допуском по цене: основной поставщик, пока он не намного дороже других"],
        ["Допуск по цене, %", "Насколько цена основного поставщика может быть выше самой низкой, чтобы его всё "
                              "равно выбрали. Работает только для алгоритма «Приоритет с допуском»", "5 %"],
        ["Срок действия цены, дней", "Цены из прайсов, которые не обновлялись дольше этого срока, не используются. "
                                     "Защищает от заказа по устаревшим ценам", "0 — без ограничения. Поставьте "
                                                                               "30, если прайсы приходят часто"],
        ["Вес цены, срока и приоритета", "Только для взвешенной оценки: насколько важен каждый признак. Чем больше "
                                         "вес, тем сильнее он влияет на выбор. Сумма весов обычно равна 1",
         "0,6 / 0,25 / 0,15"],
        ["Подбирать автоматически при анализе", "Назначать поставщика каждой рекомендации сразу при расчёте. Если "
                                                "выключить, поставщиков выбирают вручную или кнопкой «Подобрать "
                                                "поставщиков»", "Включено"],
        ["Только приоритетные поставщики", "Если у товара есть цены основных (приоритетных) поставщиков, выбирать "
                                           "только среди них", "Выключено"],
        ["Учитывать минимальную партию и кратность", "Округлять количество до условий поставщика. Если он продаёт "
                                                     "только коробками по 10 штук, вместо 7 штук будет 10",
         "Включено"],
        ["Исключать предложения без наличия", "Не выбирать поставщика, у которого по прайсу товара меньше, чем "
                                              "нужно заказать", "Выключено. Включите, если прайсы содержат "
                                                                "остатки поставщика"],
    ], [0.24, 0.48, 0.28], first_bold=True))
    s.append(example("Основной поставщик продаёт товар за 104 ₽, самый дешёвый — за 100 ₽. Разница 4 %, это в пределах "
                     "допуска 5 %, поэтому заказ уйдёт основному поставщику. При цене 106 ₽ система выберет того, "
                     "кто дешевле."))

    s += H2("13.6. Сезонность")
    s.append(P("Многие товары продаются по-разному в разные месяцы. Чтобы зимой не остаться без средств от "
               "простуды, а летом не переплатить за них, система строит для каждого товара профиль по месяцам: "
               "индекс 1,00 — обычный месяц, 1,40 — на 40 % больше обычного, 0,70 — на 30 % меньше. Профили видны "
               "в отчёте «Сезонность»."))
    s.append(shot("44-set-seasonality.png", "Рис. 23. Блок «Сезонность»", max_h=80 * mm))
    s.append(table([
        ["Настройка", "Что означает", "По умолчанию и совет"],
        ["Режим", "«Годовой профиль по истории» — индексы месяцев считаются по продажам прошлых лет. «Только по "
                  "окну анализа» — учитывается лишь тенденция последних дней без годового профиля. «Не учитывать» "
                  "— сезонность отключена", "Годовой профиль по истории"],
        ["История для профиля, лет", "За сколько прошлых лет брать продажи для профиля (от 1 до 5). Чем больше лет, "
                                     "тем надёжнее профиль", "2 года"],
        ["Уровень профиля", "Чей профиль использовать: самого товара, его группы или товара, а при нехватке данных "
                            "— группы. Новый товар так получает профиль похожих товаров",
         "Товар, при нехватке данных — группа"],
        ["Минимум месяцев истории", "Сколько полных месяцев продаж нужно товару, чтобы строить собственный профиль",
         "12 месяцев"],
        ["Сила учёта α", "Насколько сильно применять сезонность: 0 — не применять, 1 — полностью. Промежуточные "
                         "значения смягчают колебания", "0,8"],
        ["Индекс не ниже / не выше", "Пределы индекса месяца, чтобы единичный необычный год не дал слишком "
                                     "маленькую или слишком большую закупку", "0,5 и 2,5"],
        ["Учитывать день недели", "Для коротких периодов закупки учитывать, что в разные дни недели продажи "
                                  "разные, например в выходные меньше", "Включено"],
    ], [0.24, 0.48, 0.28], first_bold=True))

    s += H2("13.7. Учёт товара в пути")
    s.append(P("Товар, который уже заказан, но ещё не пришёл, нужно вычесть из новой закупки, иначе его закажут "
               "второй раз. Информация о нём может приходить из двух мест: из остатков учётной системы (колонка "
               "«В пути») и из заказов поставщикам в этой программе."))
    s.append(shot("45-set-transit.png", "Рис. 24. Блок «Учёт товара в пути»", max_h=45 * mm))
    s.append(table([
        ["Вариант", "Когда выбирать"],
        ["Наибольшее из остатков и заказов", "Вариант по умолчанию. Подходит, когда заказы есть и в учётной "
                                             "системе, и здесь: берётся большее значение, поэтому товар не "
                                             "считается дважды"],
        ["Только заказы поставщикам", "Заказы оформляются только в этой программе, а учётная система товар в пути "
                                      "не передаёт"],
        ["Только поле «В пути» в остатках", "Заказы ведутся в учётной системе, а эта программа используется только "
                                            "для расчёта"],
        ["Сумма остатков «в пути» и заказов", "В колонке «В пути» учётная система передаёт только перемещения между "
                                              "аптеками, а заказы поставщикам оформляются здесь"],
    ], [0.34, 0.66], first_bold=True))
    s.append(P("Заказ учитывается, пока он в статусе «Отправлен» или «В пути», и только по ещё не полученному "
               "количеству. Если ожидаемая дата поставки позже конца периода закупки, такой заказ не уменьшает "
               "текущую закупку."))

    s += H2("13.8. Заказы поставщикам")
    s.append(P("Как выглядят письма с заказами и куда сохраняются файлы ЭДО. Эти значения подставляются в окно "
               "«Отправить поставщику», где их можно поправить перед отправкой."))
    s.append(shot("46-set-orders.png", "Рис. 25. Блок «Заказы поставщикам»", max_h=100 * mm))
    s.append(table([
        ["Настройка", "Что означает", "По умолчанию и совет"],
        ["Тема письма", "Тема письма с заказом. Слова в фигурных скобках заменяются данными заказа (см. таблицу "
                        "ниже)", "Заказ {number} от {date} — {organization}"],
        ["Текст письма", "Текст письма поставщику с теми же подстановками", "Приветствие, номер, сумма, адрес "
                                                                             "доставки и просьба подтвердить заказ"],
        ["Адрес для ответа (Reply-To)", "Куда придёт ответ поставщика, когда он нажмёт «Ответить». Если пусто — на "
                                        "общий адрес отправителя", "Укажите общий ящик отдела закупок"],
        ["Скрытая копия (закупщикам)", "Кому отправлять копию каждого заказа. Поставщик эти адреса не видит. "
                                       "Несколько адресов — через запятую", "Пусто"],
        ["Прикладывать PDF / Excel", "Какие файлы заказа вкладывать в письмо: PDF для печати, Excel для загрузки в "
                                     "программу поставщика", "Оба включены"],
        ["После отправки сразу «В пути»", "Сразу считать отправленный заказ отгруженным. Если выключено, статус «В "
                                          "пути» ставится вручную после подтверждения поставщика",
         "Выключено"],
        ["GLN покупателя (ЭДО)", "13-значный код вашей организации в системе ЭДО. Его выдаёт оператор ЭДО или "
                                 "ассоциация GS1", "Нужен только для отправки через ЭДО"],
        ["Папка исходящих документов ЭДО", "Папка на сервере, в которую программа записывает файлы заказов. "
                                           "Оттуда их забирает программа оператора ЭДО",
         "Путь сообщает ИТ-специалист или оператор ЭДО"],
    ], [0.24, 0.48, 0.28], first_bold=True))
    s.append(Spacer(1, 3 * mm))
    s.append(P("Подстановки, которые можно использовать в теме и тексте письма:"))
    s.append(table([
        ["Подстановка", "Что вставляется"],
        ["{number}", "Номер заказа, например ЗП-000004"],
        ["{date}", "Дата заказа"],
        ["{organization}", "Название вашей организации"],
        ["{supplier}", "Название поставщика"],
        ["{branch}", "Аптека и адрес доставки"],
        ["{amount}", "Сумма заказа"],
        ["{expected}", "Ожидаемая дата поставки (только в тексте письма)"],
    ], [0.25, 0.75], first_bold=True))

    s += H2("13.9. Импорт данных и расписание")
    s.append(P("Последний блок страницы задаёт, откуда и как загружать справочники, остатки, продажи и прайсы. "
               "Поля блока и режимы загрузки описаны в разделе 4. Кнопка «Расписание» открывает окно "
               "автоматической загрузки:"))
    s.append(table([
        ["Поле", "Что означает"],
        ["Режим повтора", "Через интервал (несколько раз в день), ежедневно, по выбранным дням недели или "
                          "ежемесячно"],
        ["Интервал, сек.", "Как часто проверять источник в режиме «Через интервал». 3600 — раз в час"],
        ["Время начала и окончания", "В какие часы разрешена загрузка, например с 08:00 до 18:00"],
        ["Повторять каждые N дней", "Для ежедневного режима: 1 — каждый день, 2 — через день"],
        ["Дни недели / День месяца", "В какие дни запускать загрузку для недельного и месячного режима"],
        ["Пропускать праздники", "Не загружать в праздничные дни"],
        ["Запустить сразу после сохранения", "Первая загрузка выполнится сразу, не дожидаясь расписания"],
        ["Останавливать при ошибке", "Если загрузка завершилась ошибкой, следующие запуски не выполняются, пока "
                                     "ошибку не исправят"],
        ["Максимальное число попыток", "Сколько раз повторить загрузку при временной ошибке, например если файл "
                                       "ещё не дописан"],
    ], [0.3, 0.7], first_bold=True))
    s.append(note("Включите «Не загружать повторно неизменённые файлы». Тогда при частом расписании система не "
                  "будет заново загружать те же файлы, а «Последние загрузки» останутся читаемыми."))

    # 14
    s += H1("14. Методика расчёта")
    s += H2("14.1. Рекомендация по закупке")
    s.append(table([
        ["Шаг", "Формула", "Пояснение"],
        ["Средний дневной спрос", "§dср = ΣD′ / N", "N — дней в периоде анализа, включая дни без продаж"],
        ["Разброс спроса", "§σ = √(Σ(D′ᵢ − dср)² / (N − 1))", "Стандартное отклонение дневных продаж"],
        ["Тренд", "§b = Σ(xᵢ − xср)(D′ᵢ − dср) / Σ(xᵢ − xср)²", "Наклон линейной регрессии, вклад ограничивается"],
        ["Очищенный спрос", "§d₀ = dср / Kср.анализ", "Kср.анализ — средний Kмес периода анализа; d₀ — спрос без сезонности"],
        ["Прогноз до начала закупки", "§F₀ = Σₜ max(0; d₀ + b·t)·Kдн(t)·Kмес(t)", "t — дни до начала периода закупки"],
        ["Прогноз на период", "§F = Σₜ max(0; d₀ + b·t)·Kдн(t)·Kмес(t)", "t — дни периода закупки, f = F / H"],
        ["Товар в пути", "§Tзак = Σ(Qзаказа − Qполучено);  T = max(Tост; Tзак)", "Заказы «Отправлен» и «В пути»; вариант T — в настройках"],
        ["Доступный запас", "§S = Q − R + T;  S₀ = max(0; S − F₀)", "Q — остаток, R — резерв, T — в пути"],
        ["Страховой запас", "§SS = ⌈Z · σ · Kпик · √max(1; L)⌉", "Z — уровень сервиса, L — срок доставки"],
        ["Точка заказа", "§ROP = ⌈f · L⌉ + SS", "Справочно"],
        ["Потребность", "§Qп = max(0; F + SS − S₀)", "Покрыть прогноз и страховой запас"],
        ["Срок годности", "§Q = min(Qп; ⌈f · Tг⌉ − S₀)", "Не больше, чем продастся за срок хранения Tг"],
        ["Обязательный минимум", "§Q = max(Q; Qmin)", "Из карточки товара"],
        ["Кратность упаковки", "§Q = ⌈Q / k⌉ · k", "k — базовых единиц в единице закупки"],
    ], [0.22, 0.43, 0.35], first_bold=True))
    s += H2("14.2. Аномальные продажи")
    s.append(table([
        ["Величина", "Формула"],
        ["Медиана и разброс", "§Me = медиана(Dᵢ);  MAD = медиана(|Dᵢ − Me|);  s = 1,4826 · MAD"],
        ["Граница нормы", "§U = max(Me + p · s; Me · m)"],
        ["Оценка дня", "§zᵢ = (Dᵢ − Me) / s;  аномалия, если Dᵢ > U"],
        ["Замена", "§D′ᵢ = ⌊U⌋ (или Me — по настройке)"],
    ], [0.25, 0.75], first_bold=True))
    s += H2("14.3. ABC/XYZ")
    s.append(table([
        ["Класс", "Правило"],
        ["ABC", "§dᵢ = Vᵢ / ΣV · 100 %;  A: Dᵢ₋₁ < граница A;  B: Dᵢ₋₁ < граница B;  C — остальные"],
        ["XYZ", "§V = σ / xср · 100 %;  X: V ≤ граница X;  Y: V ≤ граница Y;  Z — остальные"],
    ], [0.12, 0.88], first_bold=True))
    s.append(P("Продажи периода делятся на число его дней, поэтому неполные периоды не завышают вариацию. Нужно не "
               "меньше трёх периодов с начала продаж, иначе товар относится к классу Z. Сезонные товары закономерно "
               "попадают в Z."))
    s += H2("14.4. Сезонность")
    s.append(P("Месячные продажи всех филиалов делятся на центрированную скользящую среднюю 2×12 (при истории меньше "
               "24 месяцев — на среднее). По каждому месяцу берётся медиана по годам, затем индекс сглаживается "
               "силой учёта α и ограничивается границами:"))
    s.append(P("Kмес = clamp(1 + α(K⁰ₘ − 1); Kmin; Kmax)", "formula"))
    s.append(Spacer(1, 4))

    # 15
    s += H1("15. Частые вопросы и решение проблем")
    faq = [
        ["Ситуация", "Что сделать"],
        ["На странице анализа «Рекомендации отсутствуют»",
         "Расчёт ещё не запускался или устарел. Нажмите «Анализировать». Проверьте, что движения загружены за период "
         "анализа"],
        ["Загрузка файла остановилась с ошибкой",
         "Прочитайте раздел, файл, номер записи и поле в результате. Исправьте файл и нажмите «Проверить файл» перед "
         "загрузкой. Прежние данные при ошибке не меняются"],
        ["CSV не распознан", "Раздел определяется по точному имени файла (products.csv, flows.csv…). Свои имена "
                             "задайте в «Имена файлов разделов»"],
        ["У позиции нет поставщика", "Нет действующей цены активного поставщика на этот товар. Загрузите прайс или "
                                     "проверьте сроки ValidFrom/ValidTo"],
        ["Письмо поставщику не уходит", "Проверьте адрес e-mail поставщика. Если адрес верный, обратитесь к "
                                        "администратору: нужно проверить настройки почтового сервера"],
        ["Файл ЭДО не появился", "Проверьте папку обмена и GLN в «Настройки» → «Заказы поставщикам», а также GLN "
                                 "филиала и поставщика"],
        ["Кнопки изменения неактивны", "У вас роль «Наблюдатель». Права меняет администратор"],
        ["Сезонный товар попал в класс Z", "Это ожидаемо: XYZ оценивает стабильность по месяцам, а сезонный спрос "
                                           "нестабилен. Прогноз учитывает сезонность отдельно"],
    ]
    s.append(table(faq, [0.33, 0.67], first_bold=True))
    return s


def main():
    doc = GuideDoc(OUT)
    doc.multiBuild(glue_shots(build()))
    print(OUT)


if __name__ == "__main__":
    main()
