// Выдвижное меню на телефонах и узких экранах (ширина до 992 px).
// Состояние — класс nav-open на <html>; разметку меню Blazor не перерисовывает,
// поэтому скрипт работает и в интерактивных, и в статических страницах.
(function () {
    'use strict';

    var root = document.documentElement;
    var desktop = window.matchMedia('(min-width: 992px)');

    function setOpen(open) {
        root.classList.toggle('nav-open', open);
        var buttons = document.querySelectorAll('[data-nav-toggle]');
        for (var i = 0; i < buttons.length; i++) {
            buttons[i].setAttribute('aria-expanded', open ? 'true' : 'false');
        }
        if (open) {
            var close = document.querySelector('.nav-close-btn');
            if (close) {
                close.focus({ preventScroll: true });
            }
        }
    }

    document.addEventListener('click', function (e) {
        var t = e.target;
        if (!t || !t.closest) {
            return;
        }
        if (t.closest('[data-nav-toggle]')) {
            setOpen(!root.classList.contains('nav-open'));
            return;
        }
        if (t.closest('[data-nav-close]')) {
            setOpen(false);
            return;
        }
        // Переход по пункту меню закрывает панель; кнопки групп («Данные», «Отчёты») — нет.
        if (root.classList.contains('nav-open') && t.closest('.brand-sidebar a[href]')) {
            setOpen(false);
        }
    });

    document.addEventListener('keydown', function (e) {
        if (e.key === 'Escape' && root.classList.contains('nav-open')) {
            setOpen(false);
        }
    });

    // При повороте экрана или расширении окна до настольной ширины панель закрывается.
    var onWidth = function () {
        if (desktop.matches) {
            setOpen(false);
        }
    };
    if (desktop.addEventListener) {
        desktop.addEventListener('change', onWidth);
    } else if (desktop.addListener) {
        desktop.addListener(onWidth);
    }

    // Свайп влево по открытой панели закрывает её.
    var startX = null;
    document.addEventListener('touchstart', function (e) {
        startX = root.classList.contains('nav-open') && e.touches.length === 1 ? e.touches[0].clientX : null;
    }, { passive: true });
    document.addEventListener('touchend', function (e) {
        if (startX !== null && e.changedTouches.length === 1 && startX - e.changedTouches[0].clientX > 60) {
            setOpen(false);
        }
        startX = null;
    }, { passive: true });

    window.appLayout = { open: function () { setOpen(true); }, close: function () { setOpen(false); } };
})();

// Скачивание и просмотр файлов, полученных из API (заказы поставщикам).
window.pharmacyFiles = {
    toBlob: async function (contentType, streamRef) {
        var buffer = await streamRef.arrayBuffer();
        return new Blob([buffer], { type: contentType });
    },
    download: async function (fileName, contentType, streamRef) {
        var blob = await window.pharmacyFiles.toBlob(contentType, streamRef);
        var url = URL.createObjectURL(blob);
        var a = document.createElement('a');
        a.href = url;
        a.download = fileName || 'file';
        document.body.appendChild(a);
        a.click();
        a.remove();
        setTimeout(function () { URL.revokeObjectURL(url); }, 10000);
    },
    // Открывает файл в новой вкладке; если браузер заблокировал окно — скачивает файл.
    open: async function (fileName, contentType, streamRef) {
        var blob = await window.pharmacyFiles.toBlob(contentType, streamRef);
        var url = URL.createObjectURL(blob);
        var w = window.open(url, '_blank');
        if (!w) {
            var a = document.createElement('a');
            a.href = url;
            a.download = fileName || 'file';
            document.body.appendChild(a);
            a.click();
            a.remove();
        }
        setTimeout(function () { URL.revokeObjectURL(url); }, 60000);
    }
};
