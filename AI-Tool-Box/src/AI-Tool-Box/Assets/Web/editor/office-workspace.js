/* View state stays outside saved content. C# remains responsible for Office files. */
(function () {
    let mode = 'document', active = 0, paginationTimer = 0, changing = false, composing = false, captureIndex = null;
    const paper = () => document.getElementById('paper');
    const slides = () => Array.from(paper().querySelectorAll('section.slide')).filter(el => !el.parentElement.closest('section.slide'));
    const send = payload => { if (window.chrome && window.chrome.webview) window.chrome.webview.postMessage(payload); };
    function dimension(value, fallback) {
        const number = parseFloat(value);
        return Number.isFinite(number) && number > 0 ? number : fallback;
    }
    function rememberSelection() {
        const selection = window.getSelection();
        if (!selection || !selection.rangeCount || !paper().contains(selection.anchorNode)) return null;
        return { anchor: selection.anchorNode, a: selection.anchorOffset, focus: selection.focusNode, f: selection.focusOffset };
    }
    function restoreSelection(saved) {
        if (!saved || !saved.anchor.isConnected || !saved.focus.isConnected) return;
        try { window.getSelection().setBaseAndExtent(saved.anchor, saved.a, saved.focus, saved.f); } catch (_) { }
    }
    function showSlide(index, notify = true) {
        const list = slides();
        active = Math.max(0, Math.min(list.length - 1, parseInt(index, 10) || 0));
        changing = true;
        list.forEach((slide, i) => {
            const visible = captureIndex !== null ? captureIndex === i : i === active;
            slide.classList.toggle('hv-inactive-slide', !visible);
            slide.style.setProperty('--hv-slide-width', dimension(slide.dataset.hvWidth, 960) + 'px');
            slide.style.setProperty('--hv-slide-height', dimension(slide.dataset.hvHeight, 540) + 'px');
        });
        const selected = list[captureIndex !== null ? captureIndex : active];
        if (selected) {
            paper().style.setProperty('--hv-slide-width', dimension(selected.dataset.hvWidth, 960) + 'px');
            paper().style.setProperty('--hv-slide-height', dimension(selected.dataset.hvHeight, 540) + 'px');
        }
        changing = false;
        if (notify && captureIndex === null) send({ type: 'office-page', index: active, count: list.length, mode });
        return active;
    }
    function documentSettings() {
        const first = paper().querySelector('.hv-doc-page');
        return {
            width: dimension(first?.dataset.pageWidth, 210), height: dimension(first?.dataset.pageHeight, 297),
            margin: dimension(first?.dataset.pageMargin, 20)
        };
    }
    function makePage(settings) {
        const page = document.createElement('div');
        page.className = 'hv-doc-page';
        page.dataset.pageWidth = settings.width;
        page.dataset.pageHeight = settings.height;
        page.dataset.pageMargin = settings.margin;
        page.style.setProperty('--hv-page-width', settings.width + 'mm');
        page.style.setProperty('--hv-page-height', settings.height + 'mm');
        page.style.setProperty('--hv-page-margin', settings.margin + 'mm');
        return page;
    }
    function paginate() {
        if (mode !== 'document' || changing || composing) return 0;
        changing = true;
        const p = paper(), settings = documentSettings(), selection = rememberSelection();
        const nodes = [];
        Array.from(p.childNodes).forEach(node => {
            if (node.nodeType === 1 && node.classList.contains('hv-doc-page')) nodes.push(...node.childNodes);
            else nodes.push(node);
        });
        p.replaceChildren();
        let page = makePage(settings), count = 1, overflow = false;
        p.appendChild(page);
        const available = (settings.height - 2 * settings.margin) * 96 / 25.4;
        for (const node of nodes) {
            const explicitBreak = node.nodeType === 1 && node.classList.contains('page-break');
            if (explicitBreak && page.childNodes.length) {
                page.appendChild(node);
                page = makePage(settings); p.appendChild(page); count++;
                continue;
            }
            const hasContent = Array.from(page.childNodes).some(n => n.nodeType === 1 || n.textContent.trim());
            page.appendChild(node);
            if (node.nodeType !== 1 || explicitBreak) continue;
            const pageRect = page.getBoundingClientRect();
            const scale = pageRect.width / page.offsetWidth || 1;
            const bottom = (node.getBoundingClientRect().bottom - pageRect.top) / scale;
            const padding = parseFloat(getComputedStyle(page).paddingTop);
            if (hasContent && bottom > padding + available + 2) {
                page = makePage(settings); p.appendChild(page); count++;
                page.appendChild(node);
            }
            if (node.offsetHeight > available) {
                page.classList.add('hv-page-overflow');
                overflow = true;
            }
        }
        if (!p.textContent.trim() && !p.querySelector('img,table')) {
            page.appendChild(document.createElement('p')).innerHTML = '<br>';
        }
        changing = false;
        restoreSelection(selection);
        send({ type: 'office-page', mode, index: 0, count, overflow });
        return count;
    }
    function setMode(value) {
        mode = value;
        document.documentElement.dataset.officeMode = value;
        paper().classList.toggle('hv-presentation-mode', value === 'presentation');
        paper().classList.toggle('hv-docx-mode', value === 'document');
        if (value === 'presentation') showSlide(active);
        else {
            slides().forEach(el => el.classList.remove('hv-inactive-slide'));
            if (value === 'document') paginate();
        }
    }
    function setDocumentPage(width, height, margin) {
        if (mode !== 'document') return;
        const settings = { width, height, margin };
        if (width < 100 || height < 100 || margin < 5 || margin * 2 >= Math.min(width, height)) throw new Error('纸张或页边距不合法');
        paper().querySelectorAll('.hv-doc-page').forEach(page => {
            page.dataset.pageWidth = width; page.dataset.pageHeight = height; page.dataset.pageMargin = margin;
        });
        if (!paper().querySelector('.hv-doc-page')) {
            const page = makePage(settings); while (paper().firstChild) page.appendChild(paper().firstChild); paper().appendChild(page);
        }
        paginate();
    }
    function setSlideSize(width, height) {
        if (mode !== 'presentation') return;
        slides().forEach(slide => { slide.dataset.hvWidth = width; slide.dataset.hvHeight = height; });
        showSlide(active);
        send({ type: 'hv-status', message: '画布尺寸已更新；原对象坐标保留，可继续调整排版。' });
    }
    function cleanClone() {
        const clone = paper().cloneNode(true);
        clone.querySelectorAll('.hv-inactive-slide').forEach(el => el.classList.remove('hv-inactive-slide'));
        clone.querySelectorAll('[data-office-hidden]').forEach(el => el.removeAttribute('data-office-hidden'));
        clone.querySelectorAll('.hv-page-overflow').forEach(el => el.classList.remove('hv-page-overflow'));
        return clone;
    }
    function fit(fitWindow, percent) {
        const p = paper(), wrap = document.getElementById('wrap');
        if (!wrap || mode === 'spreadsheet') return 100;
        const page = mode === 'presentation' ? slides()[captureIndex ?? active] : p.querySelector('.hv-doc-page');
        if (!page) return 100;
        const css = getComputedStyle(wrap);
        const aw = wrap.clientWidth - parseFloat(css.paddingLeft) - parseFloat(css.paddingRight) - 18;
        const ah = wrap.clientHeight - parseFloat(css.paddingTop) - parseFloat(css.paddingBottom) - 18;
        const factor = mode === 'presentation' ? Math.min(aw / page.offsetWidth, ah / page.offsetHeight) : aw / page.offsetWidth;
        const zoom = fitWindow ? Math.max(10, Math.min(160, factor * 100)) : percent;
        p.style.zoom = zoom + '%';
        return zoom;
    }
    document.addEventListener('compositionstart', () => { composing = true; clearTimeout(paginationTimer); });
    document.addEventListener('compositionend', () => {
        composing = false;
        if (mode === 'document') paginationTimer = setTimeout(paginate, 1000);
    });
    document.addEventListener('input', event => {
        if (composing || event.isComposing || mode !== 'document' || !paper()?.contains(event.target)) return;
        clearTimeout(paginationTimer);
        paginationTimer = setTimeout(paginate, 1000);
    });
    document.addEventListener('keydown', event => {
        if (mode !== 'presentation' || !['PageUp', 'PageDown'].includes(event.key)) return;
        const selection = window.getSelection();
        if (selection?.anchorNode && paper().contains(selection.anchorNode) && selection.toString()) return;
        event.preventDefault();
        const next = showSlide(active + (event.key === 'PageDown' ? 1 : -1));
        if (window.__hvx) window.__hvx.setActive(next);
    });
    window.__officeWorkspace = {
        setMode, showSlide, paginate, fit, setDocumentPage, setSlideSize, documentSettings,
        current: () => active,
        cleanHtml: () => cleanClone().innerHTML,
        beginCapture: index => { captureIndex = index; showSlide(active, false); },
        endCapture: () => { captureIndex = null; showSlide(active, false); }
    };
})();
