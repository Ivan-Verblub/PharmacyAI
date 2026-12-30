# Руководство пользователя

`PharmacyAI-user-guide.pdf` — руководство пользователя «4iT Помощник закупок»: роли, интерфейс, импорт,
справочники, анализ и рекомендации, поставщики, печатные формы, заказы поставщикам, отчёты, настройки,
методика расчёта, админ-панель и частые вопросы.

Пересборка после изменений:

```
pip install reportlab
python3 docs/user-guide/build_user_guide.py
```

Нужны шрифты Noto Sans (Regular, Bold) и DejaVu Sans / DejaVu Sans Mono. На Windows положите
`NotoSans-Regular.ttf`, `NotoSans-Bold.ttf`, `DejaVuSans.ttf`, `DejaVuSansMono.ttf` в `docs/user-guide/fonts/`.
Скриншоты — в `docs/user-guide/img/` (демо-организация из `demo/`).
