/* Only the renderer measures CSS. The host builds DOCX/PPTX with C# Open XML. */
(function () {
    const properties = ['font-family', 'font-size', 'font-weight', 'font-style', 'color', 'text-decoration',
        'text-align', 'line-height', 'letter-spacing', 'vertical-align', 'white-space',
        'padding-top', 'padding-right', 'padding-bottom', 'padding-left',
        'margin-top', 'margin-right', 'margin-bottom', 'margin-left',
        'border-top-width', 'border-top-style', 'border-top-color', 'border-radius'];
    const isTransparent = value => !value || value === 'transparent' || value === 'rgba(0, 0, 0, 0)';
    window.__officeLayout = {
        capture: function () {
            const paper = document.getElementById('paper');
            if (!paper) throw new Error('编辑器尚未就绪');
            const wasExporting = document.documentElement.classList.contains('hv-office-export');
            document.documentElement.classList.add('hv-office-export');
            try {
            const clone = paper.cloneNode(true);
            const originals = [paper, ...paper.querySelectorAll('*')];
            const copies = [clone, ...clone.querySelectorAll('*')];
            for (let index = 0; index < originals.length; index++) {
                const source = originals[index], target = copies[index];
                const css = getComputedStyle(source);
                for (const property of properties) target.style.setProperty(property, css.getPropertyValue(property));
                if (!isTransparent(css.backgroundColor)) target.style.backgroundColor = css.backgroundColor;
                const slide = source.closest('section.slide');
                if (slide && source !== slide) {
                    const rect = source.getBoundingClientRect(), page = slide.getBoundingClientRect();
                    const scaleX = page.width / slide.offsetWidth, scaleY = page.height / slide.offsetHeight;
                    if (scaleX > 0 && scaleY > 0) {
                        target.dataset.officeX = String((rect.left - page.left) / scaleX);
                        target.dataset.officeY = String((rect.top - page.top) / scaleY);
                        target.dataset.officeWidth = String(rect.width / scaleX);
                        target.dataset.officeHeight = String(rect.height / scaleY);
                    }
                }
                if (source.matches('section.slide')) {
                    target.dataset.hvWidth = String(source.offsetWidth);
                    target.dataset.hvHeight = String(source.offsetHeight);
                    // Keep plain backgrounds; CSS images become an explicit image behind the content.
                    const image = /^url\(["']?(.*?)["']?\)$/.exec(css.backgroundImage);
                    if (image) {
                        const background = document.createElement('img');
                        background.src = image[1];
                        background.dataset.officeX = '0'; background.dataset.officeY = '0';
                        background.dataset.officeWidth = String(source.offsetWidth);
                        background.dataset.officeHeight = String(source.offsetHeight);
                        target.prepend(background);
                    }
                    if (css.backgroundImage && css.backgroundImage !== 'none' && !image)
                        target.dataset.officeUnsupportedBackground = css.backgroundImage;
                }
                if (source.tagName === 'IMG') {
                    target.src = source.currentSrc || source.src;
                    target.style.width = css.width;
                    target.style.height = css.height;
                }
                if (css.display === 'none' || css.visibility === 'hidden') target.dataset.officeHidden = 'true';
                target.removeAttribute('contenteditable');
            }
            clone.querySelectorAll('.hvx-tb-handle,script,noscript,[data-office-hidden="true"],.slide-notes').forEach(el => el.remove());
            // Native DOCX writer reads page metadata, but lets Word reflow automatic pages.
            clone.querySelectorAll('.hv-inactive-slide').forEach(el => el.classList.remove('hv-inactive-slide'));
            clone.style.zoom = '';
            return clone.innerHTML;
            } finally {
                if (!wasExporting) document.documentElement.classList.remove('hv-office-export');
            }
        }
    };
})();
