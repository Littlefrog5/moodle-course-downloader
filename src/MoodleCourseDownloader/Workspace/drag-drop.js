'use strict';

let reviewDrag = null;
let dragLanding = null;
const reviewRowMotion = new Set();
const dragEase = 'cubic-bezier(.2, .78, .28, 1)';

let dropAnimation = null;
let dropFeedbackTimer = null;
const reduceMotion = matchMedia('(prefers-reduced-motion: reduce)');
reduceMotion.addEventListener('change', event => { if (event.matches) stopCourseReveal(); });
reduceMotion.addEventListener('change', event => { if (event.matches) dropAnimation?.cancel(); });
reduceMotion.addEventListener('change', event => {
    if (!event.matches) return;
    if (dragLanding) hideReviewDragPreview();
    stopReviewRowMotion();
});

function beginReviewDrag(event) {
    const handle = event.target.closest('.drag-handle');
    if (!handle || !event.isPrimary || event.button !== 0 || reviewDrag || !canReclassify()) return;
    const row = handle.closest('[data-file]');
    const review = state.review;
    const id = Number(row.dataset.file);
    const file = review.files.get(id);
    if (!file || file.pendingMetadata) return;

    event.preventDefault();
    hideReviewDragPreview();
    stopReviewRowMotion();
    const origin = row.getBoundingClientRect();
    const capture = $('reviewList');
    try { capture.setPointerCapture(event.pointerId); }
    catch { return; } // Pointer ended while the handle was being pressed.
    reviewDrag = {
        pointer: event.pointerId, capture, row, review, active: false, category: null,
        ids: review.picked.has(id) ? [...review.picked] : [id], origin,
        x: event.clientX, y: event.clientY, drawerWasOpen: categoryDrawerOpen
    };
    send('catalogDrag', { held: true });
}

function updateReviewDrag(event) {
    const drag = reviewDrag;
    if (!drag || event.pointerId !== drag.pointer) return;
    if (!drag.row.isConnected || drag.review !== state.review || !canReclassify() ||
        (event.pointerType === 'mouse' && !(event.buttons & 1))) { endReviewDrag(); return; }
    if (drag.recoveryTimer) {
        if (event.pointerType !== 'mouse' || !(event.buttons & 1)) { endReviewDrag(); return; }
        clearTimeout(drag.recoveryTimer);
        drag.recoveryTimer = null;
    }
    const { clientX: x, clientY: y } = event;
    const preview = $('dragPreview');
    if (!drag.active) {
        if (Math.hypot(x - drag.x, y - drag.y) < 5) return;
        clearCategoryDropFeedback();
        drag.active = true;
        $('reviewView').dataset.dragging = drag.ids.length > 1 ? 'group' : 'single';
        $('categoryDrawer').dataset.dragging = 'true';
        // The visual copy never participates in hit-testing, selection, labels or keyboard focus.
        const copy = drag.row.cloneNode(true);
        copy.classList.replace('review-row', 'drag-row');
        delete copy.dataset.file;
        delete copy.dataset.picked;
        for (const node of copy.querySelectorAll('[id], [title]')) {
            node.removeAttribute('id');
            node.removeAttribute('title');
        }
        preview.prepend(copy);
        preview.style.width = `${drag.origin.width}px`;
        preview.style.minHeight = `${drag.origin.height}px`;
        preview.dataset.group = String(drag.ids.length > 1);
        drag.row.dataset.dragSource = 'true';
        setText($('dragPreviewCount'), reviewFileCount(drag.ids.length));
        preview.hidden = false;
        setCategoryDrawerOpen(true);
        updateCategoryTargetStates();
        paintOrganizeHint();
    }
    const candidate = dropCategoryAt(x, y);
    if (candidate !== drag.category) {
        if (drag.category) delete folderButtons.get(drag.category)?.folder.dataset.dragOver;
        if (candidate) folderButtons.get(candidate).folder.dataset.dragOver = 'true';
        preview.dataset.overTarget = String(Boolean(candidate));
        drag.category = candidate;
        paintOrganizeHint();
    }
    preview.style.transform = `translate(${drag.origin.left + x - drag.x}px, ${drag.origin.top + y - drag.y}px)`;
}

function dropCategoryAt(x, y) {
    return document.elementFromPoint(x, y)?.closest('button[data-drop-category]:not(:disabled)')?.dataset.dropCategory ?? null;
}

function finishReviewDrag(event) {
    const drag = reviewDrag;
    if (!drag || event.pointerId !== drag.pointer) return;
    const category = drag.active && drag.row.isConnected && state.review === drag.review && canReclassify() &&
        dropCategoryAt(event.clientX, event.clientY);
    const target = category && folderButtons.get(category)?.folder.getBoundingClientRect();
    const before = target && !reduceMotion.matches ? visibleReviewRowPositions() : null;
    if (drag.active) {
        $('dragPreview').style.transform = `translate(${drag.origin.left + event.clientX - drag.x}px, ${drag.origin.top + event.clientY - drag.y}px)`;
        $('dragPreview').dataset.overTarget = String(Boolean(target));
    }
    endReviewDrag(target ? { target } : { returnToSource: true });
    if (target) {
        moveReviewFiles(drag.ids, category);
        if (before) animateReviewRowReflow(before);
    }
}

function endReviewDrag({ target = null, returnToSource = false } = {}) {
    const drag = reviewDrag;
    if (!drag) {
        hideReviewDragPreview();
        stopReviewRowMotion();
        return;
    }
    reviewDrag = null;
    clearTimeout(drag.recoveryTimer);
    send('catalogDrag', { held: false });
    queueMicrotask(() => {
        if (!target && drag.redraw && state.review === drag.review) renderReview();
        applyPendingReview();
    });
    if (drag.capture.hasPointerCapture(drag.pointer)) drag.capture.releasePointerCapture(drag.pointer);
    if (!drag.active) return;
    if (drag.category) delete folderButtons.get(drag.category)?.folder.dataset.dragOver;
    delete $('reviewView').dataset.dragging;
    delete $('categoryDrawer').dataset.dragging;
    setCategoryDrawerOpen(drag.drawerWasOpen);
    updateCategoryTargetStates();
    paintOrganizeHint();
    const source = returnToSource && drag.row.isConnected ? drag.row : null;
    if (!source || reduceMotion.matches) delete drag.row.dataset.dragSource;
    if ((target || source) && !reduceMotion.matches) settleReviewDragPreview(target, source);
    else hideReviewDragPreview();
}

function settleReviewDragPreview(target, source) {
    const preview = $('dragPreview');
    const from = preview.getBoundingClientRect();
    const destination = target || source.getBoundingClientRect();
    const inView = destination.bottom > 0 && destination.top < innerHeight && destination.width > 0;
    const left = inView ? destination.left + (destination.width - from.width) / 2 : from.left;
    const top = inView ? destination.top + (destination.height - from.height) / 2 : from.top;
    const scale = target && inView ? Math.min(.45, destination.width / from.width, destination.height / from.height) : 1;
    const animation = preview.animate([
        { transform: preview.style.transform, opacity: 1 },
        { transform: `translate(${left}px, ${top}px) scale(${scale})`, opacity: target || !inView ? 0 : .75 }
    ], { duration: target ? 170 : 155, easing: dragEase, fill: 'forwards' });
    dragLanding = { source, animation };
    animation.finished.then(() => {
        if (dragLanding?.animation === animation) hideReviewDragPreview();
    }, () => {});
}

function hideReviewDragPreview() {
    if (dragLanding?.source) delete dragLanding.source.dataset.dragSource;
    dragLanding?.animation.cancel();
    dragLanding = null;
    const preview = $('dragPreview');
    preview.hidden = true;
    delete preview.dataset.overTarget;
    preview.querySelector('.drag-row')?.remove();
}

function visibleReviewRowPositions() {
    const list = $('reviewList');
    const bounds = list.getBoundingClientRect();
    const top = Math.max(0, bounds.top);
    const bottom = Math.min(innerHeight, bounds.bottom);
    const positions = new Map();
    for (const row of list.children) {
        if (!row.dataset.file) continue;
        const rect = row.getBoundingClientRect();
        if (rect.top >= bottom) break;
        if (rect.bottom > top) positions.set(row.dataset.file, { row, top: rect.top });
    }
    return positions;
}

function animateReviewRowReflow(before) {
    const moved = [];
    for (const [id, { row, top }] of visibleReviewRowPositions()) {
        const previous = before.get(id);
        if (previous && Math.abs(previous.top - top) > .5) moved.push([row, previous.top - top]);
    }
    for (const [row, offset] of moved) {
        const animation = row.animate([{ transform: `translateY(${offset}px)` }, { transform: 'none' }],
            { duration: 180, easing: dragEase });
        reviewRowMotion.add(animation);
        animation.finished.then(() => reviewRowMotion.delete(animation), () => reviewRowMotion.delete(animation));
    }
}

function stopReviewRowMotion() {
    for (const animation of reviewRowMotion) animation.cancel();
    reviewRowMotion.clear();
}


// Releasing capture on Escape can synthesize a click on the handle's row.
// Only consume clicks from that pointer sequence, never a keyboard activation.
let gripPointer = null;
document.addEventListener('pointerdown', event => {
    if (event.isPrimary) gripPointer = event.target.closest('#reviewList .drag-handle') ? event.pointerId : null;
    if (!event.target.closest('#reviewContextMenu')) closeReviewMenu();
}, true);
$('reviewList').addEventListener('click', event => {
    if (gripPointer !== null && event.pointerId === gripPointer && event.detail > 0) {
        gripPointer = null;
        event.preventDefault();
        event.stopPropagation();
    }
}, true);
document.addEventListener('focusin', event => {
    if (!event.target.closest('#reviewContextMenu')) closeReviewMenu();
});
document.addEventListener('wheel', () => closeReviewMenu(true), { capture: true, passive: true });
window.addEventListener('resize', () => closeReviewMenu(true));
$('reviewList').addEventListener('pointerdown', beginReviewDrag);
window.addEventListener('pointermove', updateReviewDrag);
window.addEventListener('pointerup', finishReviewDrag);
window.addEventListener('pointercancel', event => {
    if (event.pointerId === reviewDrag?.pointer) endReviewDrag();
});
window.addEventListener('lostpointercapture', event => {
    const drag = reviewDrag;
    if (!drag || drag.pointer !== event.pointerId || event.target !== drag.capture || drag.capture.hasPointerCapture(drag.pointer)) return;
    // WebView can drop mouse capture between press and the first movement. Retry once,
    // never after a real cancellation, blur, release, or an already active drag.
    if (!drag.active && !drag.retried && event.pointerType === 'mouse' && (event.buttons & 1) && drag.row.isConnected) {
        drag.retried = true;
        try {
            drag.capture.setPointerCapture(drag.pointer);
            if (drag.capture.hasPointerCapture(drag.pointer)) return;
        } catch { endReviewDrag(); return; }
        // Some WebView2 mouse streams continue on window without acquiring capture.
        // Require a matching held movement promptly, otherwise release the host's drag lock.
        drag.recoveryTimer = setTimeout(() => { if (reviewDrag === drag) endReviewDrag(); }, 250);
        return;
    }
    endReviewDrag();
});
window.addEventListener('blur', () => { closeReviewMenu(true); endReviewDrag(); });
document.addEventListener('keydown', event => {
    if (event.ctrlKey && !event.altKey && !event.shiftKey && event.key.toLowerCase() === 'f' &&
        !document.querySelector('dialog[open]') && !reviewDrag && !reviewMenu) {
        const field = state.view === 'courses' ? $('courseSearch') : state.view === 'review' ? $('reviewSearch') : null;
        if (field?.getClientRects().length) {
            event.preventDefault();
            field.focus();
            field.select();
            return;
        }
    }
    if (reviewMenu && event.target === $('reviewPreviewAction') && (event.key === 'Enter' || event.key === ' ')) {
        event.preventDefault();
        beginReviewPreview();
    } else if (event.key === 'Escape' && reviewMenu) {
        event.preventDefault();
        closeReviewMenu(true);
    } else if (event.key === 'Escape' && reviewDrag) {
        event.preventDefault();
        endReviewDrag({ returnToSource: true });
    } else if (event.key === 'Escape' && previewLoading) {
        event.preventDefault();
        finishReviewPreview(true, true);
    }
});
