#!/usr/bin/env python3
"""Генератор демонстрационных данных PharmacyAI (пакет обмена PharmacyAI.Exchange).

Запуск: python demo/generate_demo_data.py [--end 2026-12-28] [--out demo/data]
Данные вымышленные, генератор детерминирован (одинаковый результат при каждом запуске).
"""
import argparse, csv, io, json, math, os, random, zipfile
from datetime import date, timedelta

ap = argparse.ArgumentParser()
ap.add_argument("--end", default="2026-12-28", help="последний день истории продаж")
ap.add_argument("--years", type=int, default=2, help="лет истории")
ap.add_argument("--out", default=os.path.join(os.path.dirname(os.path.abspath(__file__)), "data"))
args = ap.parse_args()
END = date.fromisoformat(args.end)
START = date(END.year - args.years, END.month, END.day) + timedelta(days=1)
OUT = args.out
os.makedirs(OUT, exist_ok=True)
rnd = random.Random(20261229)

def gln(n):
    """GLN из 13 цифр с контрольной цифрой (префикс 460 — Россия, номера вымышленные)."""
    body = f"460999{n:06d}"
    s = sum(int(d) * (3 if i % 2 else 1) for i, d in enumerate(body))
    return body + str((10 - s % 10) % 10)

units = [
    ("unit-pcs", "796", "Штука", "шт"),
    ("unit-pack", "778", "Упаковка", "уп"),
    ("unit-box", "812", "Коробка", "кор"),
]
branches = [
    ("branch-main", "001", "Аптека №1 «Центральная»", "г. Мурманск, пр. Ленина, 54", "true", gln(101)),
    ("branch-north", "002", "Аптека №2 «Северная»", "г. Мурманск, ул. Героев Североморцев, 12", "true", gln(102)),
    ("branch-station", "003", "Аптека №3 «Вокзальная»", "г. Мурманск, ул. Коминтерна, 16", "true", gln(103)),
]
BR = [b[0] for b in branches]
BR_K = {"branch-main": 1.0, "branch-north": 0.7, "branch-station": 0.45}

groups = [
    ("g-med", "01", "Лекарственные средства", "", 1),
    ("g-cold", "0101", "Простуда и грипп", "g-med", 1),
    ("g-antipyr", "010101", "Жаропонижающие", "g-cold", 1),
    ("g-antivir", "010102", "Противовирусные", "g-cold", 2),
    ("g-cough", "010103", "От кашля и боли в горле", "g-cold", 3),
    ("g-nose", "010104", "Средства от насморка", "g-cold", 4),
    ("g-pain", "0102", "Обезболивающие", "g-med", 2),
    ("g-abx", "0103", "Антибиотики", "g-med", 3),
    ("g-gi", "0104", "Желудочно-кишечные", "g-med", 4),
    ("g-cardio", "0105", "Сердечно-сосудистые", "g-med", 5),
    ("g-allergy", "0106", "Противоаллергические", "g-med", 6),
    ("g-vit", "02", "Витамины и БАД", "", 2),
    ("g-medtech", "03", "Медицинские изделия", "", 3),
    ("g-dress", "0301", "Перевязочные средства", "g-medtech", 1),
    ("g-devices", "0302", "Приборы и тесты", "g-medtech", 2),
    ("g-care", "04", "Гигиена и уход", "", 4),
    ("g-sun", "0401", "Солнцезащитные средства", "g-care", 1),
    ("g-repel", "0402", "Репелленты", "g-care", 2),
]
categories = [
    ("c-otc", "OTC", "Безрецептурные", "Отпуск без рецепта"),
    ("c-rx", "RX", "Рецептурные", "Отпуск по рецепту врача"),
    ("c-vital", "ЖНВЛП", "ЖНВЛП", "Жизненно необходимые и важнейшие лекарственные препараты"),
    ("c-para", "ПАРА", "Сопутствующие товары", "Медизделия, косметика, гигиена"),
]

# Сезонные профили: множитель по месяцам 1..12
PROFILES = {
    "flat":    [1.0] * 12,
    "flu":     [1.45, 1.55, 1.25, 0.95, 0.7, 0.55, 0.5, 0.6, 0.95, 1.2, 1.35, 1.45],
    "cough":   [1.35, 1.4, 1.2, 1.0, 0.75, 0.6, 0.55, 0.65, 0.95, 1.15, 1.25, 1.3],
    "allergy": [0.5, 0.55, 0.8, 1.5, 2.0, 1.9, 1.5, 1.2, 0.8, 0.55, 0.5, 0.5],
    "summer":  [0.15, 0.15, 0.3, 0.6, 1.4, 2.6, 2.9, 2.2, 0.7, 0.25, 0.15, 0.2],
    "vitamin": [1.3, 1.35, 1.3, 1.1, 0.85, 0.7, 0.65, 0.7, 0.95, 1.15, 1.2, 1.3],
    "gi":      [1.25, 0.95, 0.95, 0.95, 1.05, 1.1, 1.1, 1.05, 0.95, 0.95, 0.95, 1.2],
}
# Вариативность: коэффициент вариации дневных продаж и доля дней без продаж
VAR = {"low": (0.2, 0.0), "mid": (0.35, 0.05), "high": (0.6, 0.25), "rare": (1.0, 0.8)}

# id, название, группа, категория, цена, дней доставки, срок годности, ед. закупки, коэф., мин. партия, продаж/день в «Центральной», профиль, вариативность
P = [
 ("p-paracetamol", "Парацетамол таб. 500 мг №20", "g-antipyr", "c-vital", 45.9, 2, 1095, "unit-pack", 10, 0, 14, "flu", "low"),
 ("p-ibuprofen", "Ибупрофен таб. п/о 200 мг №50", "g-pain", "c-vital", 89.0, 2, 1095, "unit-pack", 10, 0, 9, "flat", "low"),
 ("p-nurofen-kids", "Нурофен для детей сусп. 100 мг/5 мл 100 мл", "g-antipyr", "c-otc", 289.0, 3, 730, "", 1, 0, 3.5, "flu", "mid"),
 ("p-theraflu", "Терафлю пор. д/р-ра лимон №10", "g-antipyr", "c-otc", 549.0, 3, 1095, "", 1, 0, 4.5, "flu", "mid"),
 ("p-coldrex", "Колдрекс Хотрем пор. лимон №10", "g-antipyr", "c-otc", 469.0, 3, 1095, "", 1, 0, 2.5, "flu", "mid"),
 ("p-ingavirin", "Ингавирин капс. 90 мг №7", "g-antivir", "c-otc", 589.0, 3, 1095, "", 1, 0, 3, "flu", "mid"),
 ("p-kagocel", "Кагоцел таб. 12 мг №20", "g-antivir", "c-otc", 349.0, 3, 1460, "", 1, 0, 3.8, "flu", "mid"),
 ("p-arbidol", "Арбидол капс. 100 мг №20", "g-antivir", "c-otc", 499.0, 3, 1095, "", 1, 0, 2.2, "flu", "high"),
 ("p-oscillococcinum", "Оциллококцинум гран. 1 г №12", "g-antivir", "c-otc", 799.0, 5, 1825, "", 1, 0, 1.6, "flu", "high"),
 ("p-ambroxol", "Амброксол таб. 30 мг №20", "g-cough", "c-vital", 59.0, 2, 1825, "unit-pack", 10, 0, 6, "cough", "low"),
 ("p-acc", "АЦЦ 600 таб. шип. №10", "g-cough", "c-otc", 469.0, 3, 1095, "", 1, 0, 3, "cough", "mid"),
 ("p-strepsils", "Стрепсилс таб. д/рассас. мёд-лимон №24", "g-cough", "c-otc", 399.0, 3, 1095, "", 1, 0, 3.4, "cough", "mid"),
 ("p-tantum", "Тантум Верде спрей 30 мл", "g-cough", "c-otc", 449.0, 3, 1460, "", 1, 0, 1.8, "cough", "mid"),
 ("p-xylometazoline", "Ксилометазолин спрей наз. 0,1% 10 мл", "g-nose", "c-otc", 79.0, 2, 1095, "unit-pack", 10, 0, 7, "cough", "low"),
 ("p-aquamaris", "Аквамарис спрей наз. 30 мл", "g-nose", "c-otc", 399.0, 3, 1095, "", 1, 0, 2.4, "cough", "mid"),
 ("p-nimesulide", "Нимесил пор. 100 мг №30", "g-pain", "c-rx", 899.0, 3, 1095, "", 1, 0, 1.2, "flat", "mid"),
 ("p-ketorol", "Кеторол таб. 10 мг №20", "g-pain", "c-rx", 119.0, 2, 1095, "", 1, 0, 3, "flat", "low"),
 ("p-nosh-pa", "Но-шпа таб. 40 мг №64", "g-pain", "c-otc", 299.0, 2, 1825, "", 1, 0, 3.2, "flat", "low"),
 ("p-pentalgin", "Пенталгин таб. п/о №24", "g-pain", "c-otc", 329.0, 2, 730, "", 1, 0, 2.6, "flat", "low"),
 ("p-amoxicillin", "Амоксициллин капс. 500 мг №16", "g-abx", "c-rx", 159.0, 2, 1095, "", 1, 0, 2.8, "cough", "mid"),
 ("p-azithromycin", "Азитромицин капс. 500 мг №3", "g-abx", "c-rx", 199.0, 2, 1095, "", 1, 0, 1.6, "cough", "mid"),
 ("p-flemoxin", "Флемоксин Солютаб таб. 500 мг №20", "g-abx", "c-rx", 459.0, 3, 1095, "", 1, 0, 1.1, "cough", "high"),
 ("p-omeprazole", "Омепразол капс. 20 мг №30", "g-gi", "c-vital", 89.0, 2, 1095, "", 1, 0, 3.5, "gi", "low"),
 ("p-mezym", "Мезим форте таб. 20 ЕД №80", "g-gi", "c-otc", 349.0, 2, 1095, "", 1, 0, 2.8, "gi", "low"),
 ("p-smecta", "Смекта пор. 3 г №10", "g-gi", "c-otc", 199.0, 2, 1095, "", 1, 0, 3, "gi", "mid"),
 ("p-loperamide", "Лоперамид капс. 2 мг №20", "g-gi", "c-otc", 39.0, 2, 1825, "unit-pack", 10, 0, 2.5, "summer", "mid"),
 ("p-activated-carbon", "Уголь активированный таб. 250 мг №50", "g-gi", "c-otc", 25.0, 2, 1825, "unit-pack", 20, 0, 5, "gi", "low"),
 ("p-enalapril", "Эналаприл таб. 10 мг №20", "g-cardio", "c-vital", 49.0, 2, 1095, "", 1, 0, 4, "flat", "low"),
 ("p-amlodipine", "Амлодипин таб. 5 мг №30", "g-cardio", "c-vital", 69.0, 2, 1095, "", 1, 0, 3.5, "flat", "low"),
 ("p-bisoprolol", "Бисопролол таб. 5 мг №30", "g-cardio", "c-vital", 99.0, 2, 1095, "", 1, 0, 3, "flat", "low"),
 ("p-cardiomagnyl", "Кардиомагнил таб. 75 мг №100", "g-cardio", "c-otc", 299.0, 2, 1825, "", 1, 0, 2.5, "flat", "low"),
 ("p-loratadine", "Лоратадин таб. 10 мг №30", "g-allergy", "c-otc", 129.0, 2, 1095, "", 1, 0, 3.5, "allergy", "mid"),
 ("p-cetirizine", "Цетрин таб. 10 мг №20", "g-allergy", "c-otc", 229.0, 2, 1095, "", 1, 0, 2.6, "allergy", "mid"),
 ("p-zodak", "Зодак капли 10 мг/мл 20 мл", "g-allergy", "c-otc", 279.0, 3, 1095, "", 1, 0, 1.6, "allergy", "high"),
 ("p-vitd3", "Витамин D3 Аквадетрим капли 15 мл", "g-vit", "c-otc", 259.0, 3, 1095, "", 1, 0, 3.2, "vitamin", "mid"),
 ("p-vitc", "Витамин C таб. 500 мг №30", "g-vit", "c-para", 129.0, 3, 730, "", 1, 0, 4, "vitamin", "mid"),
 ("p-complivit", "Компливит таб. №60", "g-vit", "c-para", 299.0, 3, 1095, "", 1, 0, 1.8, "vitamin", "mid"),
 ("p-omega3", "Омега-3 капс. 1000 мг №30", "g-vit", "c-para", 549.0, 5, 730, "", 1, 0, 1.0, "vitamin", "high"),
 ("p-bandage", "Бинт марлевый стерильный 7 м × 14 см", "g-dress", "c-para", 49.0, 2, 1825, "unit-box", 20, 0, 3, "flat", "mid"),
 ("p-plaster", "Пластырь бактерицидный 1,9 × 7,2 см №10", "g-dress", "c-para", 69.0, 2, 1825, "unit-box", 20, 0, 4, "summer", "mid"),
 ("p-mask", "Маска медицинская трёхслойная №50", "g-dress", "c-para", 199.0, 2, 1825, "", 1, 0, 2.2, "flu", "high"),
 ("p-tonometer", "Тонометр автоматический Omron M2 Basic", "g-devices", "c-para", 3290.0, 7, 3650, "", 1, 0, 0.12, "flat", "rare"),
 ("p-thermometer", "Термометр электронный", "g-devices", "c-para", 249.0, 5, 3650, "", 1, 0, 0.6, "flu", "high"),
 ("p-covid-test", "Тест на антиген SARS-CoV-2 и гриппа", "g-devices", "c-para", 590.0, 5, 540, "", 1, 0, 0.9, "flu", "high"),
 ("p-spf50", "Крем солнцезащитный SPF 50 50 мл", "g-sun", "c-para", 799.0, 7, 1095, "", 1, 0, 0.9, "summer", "high"),
 ("p-panthenol", "Пантенол спрей 130 г", "g-sun", "c-para", 449.0, 3, 1095, "", 1, 0, 1.6, "summer", "mid"),
 ("p-repellent", "Аэрозоль от комаров Москитол 150 мл", "g-repel", "c-para", 389.0, 5, 1095, "", 1, 0, 1.4, "summer", "high"),
 ("p-old-cough-syrup", "Сироп от кашля (снят с производства)", "g-cough", "c-otc", 159.0, 3, 730, "", 1, 0, 0.0, "flat", "rare"),
]
prod = {p[0]: p for p in P}

suppliers = [
 # Id, Code, Name, Inn, Kpp, Priority, DeliveryDays, MinOrderAmount, Phone, Email, Address, Comment, IsActive, Gln, OrderChannel
 ("sup-protek", "P01", "ЗАО «ЦВ Протек» (демо)", "7724053916", "772401001", 1, 1, 5000, "+7 (495) 000-00-01", "orders.protek@demo.local", "г. Москва", "Основной дистрибьютор, заказы через ЭДО", "true", gln(201), "Edi"),
 ("sup-katren", "P02", "АО НПК «Катрен» (демо)", "5408130693", "540801001", 2, 2, 3000, "+7 (383) 000-00-02", "zakaz.katren@demo.local", "г. Новосибирск", "Второй по приоритету", "true", gln(202), "Email"),
 ("sup-puls", "P03", "ООО «Фармкомпания Пульс» (демо)", "5047045359", "504701001", 0, 3, 0, "+7 (495) 000-00-03", "zakaz.puls@demo.local", "Московская обл., г. Химки", "Дешевле, но дольше везёт", "true", gln(203), "Email"),
 ("sup-grand", "P04", "ООО «ФК Гранд Капитал» (демо)", "7701296490", "770101001", 0, 2, 2000, "+7 (495) 000-00-04", "", "г. Москва", "Заказ по телефону менеджеру", "true", "", "Manual"),
 ("sup-local", "P05", "ИП Смирнов А. В. (демо)", "519000000001", "", 0, 1, 1000, "+7 (8152) 00-00-05", "smirnov@demo.local", "г. Мурманск", "Местный поставщик медизделий и гигиены", "true", "", "Email"),
]

def season(profile, d):
    m = PROFILES[profile]
    # плавная интерполяция между серединами месяцев
    pos = (d.month - 1) + (d.day - 15) / 30.0
    i0 = math.floor(pos) % 12; i1 = (i0 + 1) % 12; t = pos - math.floor(pos)
    return m[i0] * (1 - t) + m[i1] * t

WEEKDAY = [1.05, 1.0, 1.0, 1.0, 1.1, 1.05, 0.8]   # пн..вс
# Эпидемии гриппа: даты пика и сила
FLU_WAVES = [(date(END.year - 1, 2, 5), 0.6), (date(END.year, 1, 25), 0.45), (date(END.year, 12, 20), 0.5)]
def flu_wave(d):
    return 1 + sum(k * math.exp(-((d - c).days / 12.0) ** 2) for c, k in FLU_WAVES)

def poisson_like(mean, cv):
    if mean <= 0: return 0
    if cv <= 0.3:
        return max(0, round(rnd.gauss(mean, mean * cv)))
    k = 1 / (cv * cv); theta = mean / k   # гамма-пуассоновская смесь
    lam = rnd.gammavariate(k, theta)
    # пуассон через сумму экспонент (лямбды небольшие)
    if lam > 30: return max(0, round(rnd.gauss(lam, math.sqrt(lam))))
    L = math.exp(-lam); n = 0; p = 1.0
    while True:
        p *= rnd.random()
        if p <= L: return n
        n += 1

# Аномальные продажи: (товар, филиал, дата, количество) — оптовые покупки, ошибки учёта
ANOMALIES = [
 ("p-paracetamol", "branch-main", END - timedelta(days=21), 160, "закупка детским садом"),
 ("p-mask", "branch-station", END - timedelta(days=40), 120, "оптовая покупка организацией"),
 ("p-ibuprofen", "branch-north", END - timedelta(days=12), 90, "ошибочная проводка"),
 ("p-vitc", "branch-main", END - timedelta(days=55), 80, "корпоративный заказ"),
 ("p-theraflu", "branch-main", END - timedelta(days=9), 60, "оптовая покупка"),
]
# Дефектура: товар отсутствовал — продаж нет
STOCKOUTS = [("p-kagocel", "branch-north", END - timedelta(days=35), END - timedelta(days=24))]

flows = []; fid = 0
sales_by = {}
d = START
while d <= END:
    for p in P:
        pid, *_ , base, prof, var = p
        if base <= 0 and pid != "p-old-cough-syrup": continue
        cv, zero = VAR[var]
        for b in BR:
            if pid == "p-old-cough-syrup":
                # продавался только в первый год, потом снят с производства
                if (d - START).days > 300 or b != "branch-main": continue
                mean = 1.2
            else:
                mean = base * BR_K[b] * season(prof, d) * WEEKDAY[d.weekday()]
                if prof in ("flu", "cough"): mean *= flu_wave(d)
                mean *= 1 + 0.08 * ((d - START).days / 365.0)   # небольшой рост сети
            if any(s[0] == pid and s[1] == b and s[2] <= d <= s[3] for s in STOCKOUTS): continue
            if rnd.random() < zero: continue
            q = poisson_like(mean / max(1e-9, 1 - zero), cv)
            if q > 0:
                fid += 1
                flows.append((f"f-{fid}", d.isoformat(), pid, b, 0, q, 0, 0))
                sales_by[(pid, b)] = sales_by.get((pid, b), 0) + q
    d += timedelta(days=1)
for pid, b, ad, q, _ in ANOMALIES:
    fid += 1; flows.append((f"f-{fid}", ad.isoformat(), pid, b, 0, q, 0, 0))
# Поступления: раз в неделю по каждому товару и филиалу — примерно сколько продали
inc = {}
for f in flows:
    dd = date.fromisoformat(f[1]); wk = dd - timedelta(days=dd.weekday())
    inc[(f[2], f[3], wk)] = inc.get((f[2], f[3], wk), 0) + f[5]
for (pid, b, wk), q in sorted(inc.items()):
    fid += 1
    dd = wk + timedelta(days=1)
    if dd > END: dd = END
    flows.append((f"f-{fid}", dd.isoformat(), pid, b, int(round(q * rnd.uniform(0.9, 1.1))), 0, 0, 0))
flows.sort(key=lambda r: (r[1], r[2], r[3]))

# Текущие остатки: разные ситуации для рекомендаций
def avg_recent(pid, b, days=28):
    lo = (END - timedelta(days=days)).isoformat()
    s = sum(f[5] for f in flows if f[2] == pid and f[3] == b and f[1] > lo)
    return s / days
recent = {}
lo = (END - timedelta(days=28)).isoformat()
for f in flows:
    if f[1] > lo and f[5]:
        recent[(f[2], f[3])] = recent.get((f[2], f[3]), 0) + f[5]
stocks = []; sid = 0
SPECIAL = {
    ("p-paracetamol", "branch-main"): (6, 0, 0),       # почти закончился
    ("p-theraflu", "branch-main"): (0, 0, 0),          # дефектура
    ("p-ingavirin", "branch-main"): (4, 1, 30),        # мало, но в пути 30
    ("p-kagocel", "branch-north"): (0, 0, 0),
    ("p-spf50", "branch-main"): (45, 0, 0),            # зимой — избыток
    ("p-repellent", "branch-north"): (38, 0, 0),
    ("p-tonometer", "branch-main"): (3, 0, 0),
    ("p-ibuprofen", "branch-north"): (12, 2, 0),
    ("p-amoxicillin", "branch-main"): (8, 0, 0),
    ("p-old-cough-syrup", "branch-main"): (7, 0, 0),   # неликвид
}
for p in P:
    for b in BR:
        if p[0] == "p-old-cough-syrup" and b != "branch-main": continue
        daily = recent.get((p[0], b), 0) / 28
        if (p[0], b) in SPECIAL:
            q, r, t = SPECIAL[(p[0], b)]
        else:
            q = int(round(daily * rnd.uniform(4, 55))); r = int(q * 0.05); t = 0
        sid += 1
        stocks.append((f"s-{sid}", p[0], b, q, r, t))

# Цены поставщиков
def price_rows():
    rows = []
    for p in P:
        pid, name, grp, cat, retail = p[0], p[1], p[2], p[3], p[4]
        if pid == "p-old-cough-syrup": continue
        base = retail * 0.78
        is_para = grp in ("g-dress", "g-devices", "g-sun", "g-repel")
        offers = []
        if not (grp == "g-devices" and pid == "p-tonometer"):
            offers.append(("sup-protek", base * rnd.uniform(1.0, 1.04)))
        if rnd.random() < 0.85: offers.append(("sup-katren", base * rnd.uniform(0.97, 1.04)))
        if rnd.random() < 0.7: offers.append(("sup-puls", base * rnd.uniform(0.94, 1.03)))
        if rnd.random() < 0.35 and not is_para and pid != "p-paracetamol": offers.append(("sup-grand", base * rnd.uniform(0.92, 1.02)))
        if is_para: offers.append(("sup-local", base * rnd.uniform(0.85, 1.0)))
        for sup, pr in offers:
            mult = p[8] if p[7] else 1
            minq = mult if sup == "sup-protek" and mult > 1 else 0
            avail = "" if sup != "sup-puls" or rnd.random() < 0.7 else str(rnd.choice([10, 20, 30]))
            vf, vt = (END - timedelta(days=28)).isoformat(), ""
            if sup == "sup-katren": vt = (END + timedelta(days=33)).isoformat()
            code = f"{sup.split('-')[1][:3].upper()}-{abs(hash(pid)) % 100000:05d}"
            rows.append([sup, pid, code, f"{pr:.2f}".replace(".", ","), minq, mult, avail, "", vf, vt])
    # демонстрационные особые случаи
    rows.append(["sup-grand", "p-paracetamol", "GR-PARA", "31,90", 100, 50, "", "", (END - timedelta(days=60)).isoformat(), (END - timedelta(days=5)).isoformat()])  # просроченная акция
    return rows
# детерминированный код товара у поставщика (hash в Python рандомизирован)
import hashlib
def hash(s): return int(hashlib.md5(s.encode()).hexdigest()[:8], 16)
prices = price_rows()

# --- запись CSV ---
def write_csv(path, header, rows):
    with open(path, "w", encoding="utf-8-sig", newline="") as f:
        w = csv.writer(f, delimiter=";", lineterminator="\r\n")
        w.writerow(header); w.writerows(rows)

def num(x): return str(x).replace(".", ",")
tables = {
    "units.csv": (["Id", "Code", "Name", "ShortName"], units),
    "branches.csv": (["Id", "Code", "Name", "Address", "IsActive", "Gln"], branches),
    "productGroups.csv": (["Id", "Code", "Name", "ParentId", "SortOrder"], groups),
    "productCategories.csv": (["Id", "Code", "Name", "Description"], categories),
    "products.csv": (["Id", "Name", "DeliveryDays", "StorageLife", "UnitId", "PurchaseUnitId", "PurchaseUnitRatio", "MinPurchaseQuantity", "GroupId", "CategoryId", "Price"],
        [(p[0], p[1], p[5], p[6], "unit-pcs", p[7], p[8], p[9], p[2], p[3], num(p[4])) for p in P]),
    "suppliers.csv": (["Id", "Code", "Name", "Inn", "Kpp", "Priority", "DeliveryDays", "MinOrderAmount", "Phone", "Email", "Address", "Comment", "IsActive", "Gln", "OrderChannel"], suppliers),
    "supplierPrices.csv": (["SupplierId", "ProductId", "SupplierProductCode", "Price", "MinQuantity", "Multiplicity", "Available", "DeliveryDays", "ValidFrom", "ValidTo"], prices),
    "stocks.csv": (["Id", "ProductId", "BranchId", "Quantity", "Reserve", "Transit"], stocks),
    "flows.csv": (["Id", "Date", "ProductId", "BranchId", "QuantityIncome", "QuantityOutcome", "ReserveIncome", "ReserveOutcome"], flows),
}
manifest = {"format": "PharmacyAI.Exchange", "version": 1, "createdAt": f"{END.isoformat()}T21:00:00+03:00",
            "source": "Демо-генератор PharmacyAI", "mode": "Full",
            "sections": {"supplierPrices": {"mode": "Full"}}}
zpath = os.path.join(OUT, "01-demo-full.zip")
with zipfile.ZipFile(zpath, "w", zipfile.ZIP_DEFLATED) as z:
    z.writestr("manifest.json", json.dumps(manifest, ensure_ascii=False, indent=2))
    for name, (h, rows) in tables.items():
        buf = io.StringIO(); w = csv.writer(buf, delimiter=";", lineterminator="\r\n")
        w.writerow(h); w.writerows(rows)
        z.writestr(name, "\ufeff" + buf.getvalue())

# --- 02: новый прайс Пульса (JSON, только один поставщик — цены других не трогаются) ---
puls = []
for p in P:
    if p[0] in ("p-old-cough-syrup", "p-tonometer"): continue
    if p[3] in ("c-vital",) or p[2] in ("g-antivir", "g-antipyr", "g-cough"):
        puls.append({"supplierId": "sup-puls", "productId": p[0], "supplierProductCode": f"PLS-{hash(p[0]) % 100000:05d}",
                     "price": round(p[4] * 0.78 * rnd.uniform(0.86, 0.92), 2), "multiplicity": p[8] if p[7] else 1,
                     "validFrom": (END + timedelta(days=1)).isoformat(), "validTo": (END + timedelta(days=45)).isoformat()})
with open(os.path.join(OUT, "02-puls-price-update.json"), "w", encoding="utf-8") as f:
    json.dump({"format": "PharmacyAI.Exchange", "version": 1, "source": "Прайс ООО «Фармкомпания Пульс»",
               "sections": {"supplierPrices": {"mode": "Full", "items": puls}}}, f, ensure_ascii=False, indent=2)

# --- 03: дозагрузка продаж за последнюю неделю в режиме Period (XML) ---
d_from = END - timedelta(days=6)
week = [f for f in flows if f[1] >= d_from.isoformat()]
lines = ['<?xml version="1.0" encoding="utf-8"?>',
         f'<Exchange format="PharmacyAI.Exchange" version="1" source="1С:Розница (демо)" mode="Merge">',
         f'  <Flows mode="Period" from="{d_from.isoformat()}" to="{END.isoformat()}">']
for f in week:
    q = f[5]
    if q and f[2] in ("p-theraflu", "p-paracetamol", "p-ingavirin") and f[3] == "branch-main": q = int(q * 1.3) + 1  # рост продаж
    lines.append(f'    <Flow Id="{f[0]}" Date="{f[1]}" ProductId="{f[2]}" BranchId="{f[3]}" QuantityIncome="{f[4]}" QuantityOutcome="{q}" />')
lines += ["  </Flows>", "</Exchange>"]
with open(os.path.join(OUT, "03-sales-last-week.xml"), "w", encoding="utf-8") as f:
    f.write("\n".join(lines) + "\n")

# --- 04: файл с ошибкой для показа проверки ---
with open(os.path.join(OUT, "04-broken-prices.json"), "w", encoding="utf-8") as f:
    json.dump({"format": "PharmacyAI.Exchange", "version": 1, "source": "Прайс АО НПК «Катрен» (с ошибкой)",
               "sections": {"supplierPrices": {"mode": "Full", "items": [
                   {"supplierId": "sup-katren", "productId": "p-paracetamol", "price": "36,10", "multiplicity": 10},
                   {"supplierId": "sup-katren", "productId": "p-ibuprofen", "price": "семьдесят", "multiplicity": 10}]}}},
              f, ensure_ascii=False, indent=2)

# --- 05: остатки после поступления (Merge: меняются только две записи, Id — как в полном пакете) ---
sid_of = {(r[1], r[2]): r[0] for r in stocks}
with open(os.path.join(OUT, "05-stocks-after-delivery.json"), "w", encoding="utf-8") as f:
    json.dump({"format": "PharmacyAI.Exchange", "version": 1, "source": "1С:Розница (демо)",
               "sections": {"stocks": {"mode": "Merge", "items": [
                   {"id": sid_of[("p-theraflu", "branch-main")], "productId": "p-theraflu", "branchId": "branch-main", "quantity": 40},
                   {"id": sid_of[("p-paracetamol", "branch-main")], "productId": "p-paracetamol", "branchId": "branch-main", "quantity": 120}]}}},
              f, ensure_ascii=False, indent=2)

print(f"Период продаж: {START} — {END}")
print(f"Товаров: {len(P)}, филиалов: {len(BR)}, поставщиков: {len(suppliers)}, цен: {len(prices)}, остатков: {len(stocks)}, движений: {len(flows)}")
print("Файлы:", ", ".join(sorted(os.listdir(OUT))))
