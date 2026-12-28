// Переключение темы оформления: light / dark / auto (как в системе).
// Выбор хранится в cookie pharmacy-theme. Cookie не зависят от порта, поэтому
// на одном адресе сервера тема общая для приложения и админ-панели.
// Сервер читает cookie и сразу отдаёт страницу в нужной теме; скрипт
// дополнительно обрабатывает режим «auto» и кнопки переключателя.
(function () {
    'use strict';

    var COOKIE = 'pharmacy-theme';
    var MODES = ['light', 'dark', 'auto'];
    var media = window.matchMedia ? window.matchMedia('(prefers-color-scheme: dark)') : null;

    function readMode() {
        var match = document.cookie.match(/(?:^|;\s*)pharmacy-theme=([^;]*)/);
        var value = match ? decodeURIComponent(match[1]) : '';
        return MODES.indexOf(value) >= 0 ? value : 'auto';
    }

    function resolve(mode) {
        if (mode === 'light' || mode === 'dark') {
            return mode;
        }
        return media && media.matches ? 'dark' : 'light';
    }

    function apply(mode) {
        var root = document.documentElement;
        root.setAttribute('data-theme-mode', mode);
        root.setAttribute('data-bs-theme', resolve(mode));
    }

    function save(mode) {
        document.cookie = COOKIE + '=' + encodeURIComponent(mode) +
            '; path=/; max-age=31536000; samesite=lax';
    }

    function set(mode) {
        if (MODES.indexOf(mode) < 0) {
            mode = 'auto';
        }
        save(mode);
        apply(mode);
    }

    apply(readMode());

    // Смена системной темы при режиме «Авто».
    if (media) {
        var onSystemChange = function () {
            if (readMode() === 'auto') {
                apply('auto');
            }
        };
        if (media.addEventListener) {
            media.addEventListener('change', onSystemChange);
        } else if (media.addListener) {
            media.addListener(onSystemChange);
        }
    }

    // Кнопки переключателя: <button data-theme-set="dark">. Делегирование
    // работает и на статических страницах (вход), и в интерактивных компонентах.
    document.addEventListener('click', function (e) {
        var target = e.target && e.target.closest ? e.target.closest('[data-theme-set]') : null;
        if (target) {
            e.preventDefault();
            set(target.getAttribute('data-theme-set'));
        }
    });

    // Тема из другой вкладки.
    window.addEventListener('focus', function () {
        var mode = readMode();
        if (document.documentElement.getAttribute('data-theme-mode') !== mode) {
            apply(mode);
        }
    });

    // Улучшенная навигация Blazor синхронизирует <html> с ответом сервера —
    // восстанавливаем тему после неё.
    function hookBlazor() {
        if (window.Blazor && window.Blazor.addEventListener) {
            window.Blazor.addEventListener('enhancedload', function () { apply(readMode()); });
            return true;
        }
        return false;
    }

    if (!hookBlazor()) {
        document.addEventListener('DOMContentLoaded', hookBlazor);
    }

    window.appTheme = {
        get: readMode,
        set: set,
        current: function () { return resolve(readMode()); }
    };
})();
