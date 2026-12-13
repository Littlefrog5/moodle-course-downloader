'use strict';

let reviewMenu = null;
let previewLoading = null;
let nextPreviewRequest = 0;

function closeReviewMenu(restoreFocus = false) {
    if (!reviewMenu) return;
    const { anchor, focus } = reviewMenu;
    reviewMenu = null;
    $('reviewContextMenu').hidden = true;
    $('reviewCategorySubmenu').hidden = true;
    $('reviewChangeCategoryAction').setAttribute('aria-expanded', 'false');
    anchor?.setAttribute('aria-expanded', 'false');
    if (restoreFocus && focus?.isConnected) focus.focus({ preventScroll: true });
}

function openReviewMenu(event) {
    const row = event.target.closest('.review-row[data-file]');
    const review = state.review;
    const file = row && review?.files.get(Number(row.dataset.file));
    const canModify = file && categorySpecs.some(spec => categoryTargetAvailable(file, spec));
    const canPreview = canPreviewFile(file);
    const canChange = canModify && canReclassify();
    if (state.view !== 'review' || !file || (!canPreview && !canChange && !file.deepEligible) || reviewDrag || state.picking) return;
    event.preventDefault();
    closeReviewMenu();
    const anchor = row.querySelector('.file-button');
    const focus = event.type === 'keydown' ? event.target : anchor;
    reviewMenu = { reviewId: review.id, fileId: file.id, key: file.key, anchor, focus, submenuOpen: false };
    const menu = $('reviewContextMenu');
    populateReviewMenu(file);
    anchor?.setAttribute('aria-expanded', 'true');
    menu.hidden = false;
    const bounds = (focus || row).getBoundingClientRect();
    const usePointer = event.type === 'contextmenu' && (event.clientX || event.clientY);
    const x = usePointer ? event.clientX : bounds.left;
    const y = usePointer ? event.clientY : bounds.bottom;
    menu.style.left = `${Math.max(8, Math.min(x, document.documentElement.clientWidth - menu.offsetWidth - 8))}px`;
    menu.style.top = `${Math.max(8, Math.min(y, document.documentElement.clientHeight - menu.offsetHeight - 8))}px`;
    (canChange ? $('reviewChangeCategoryAction') : canPreview ? $('reviewPreviewAction') : $('reviewDeepMarkAction')).focus({ preventScroll: true });
}

function populateReviewMenu(file, openSubmenu = false) {
    const change = $('reviewChangeCategoryAction');
    const submenu = $('reviewCategorySubmenu');
    const canModify = categorySpecs.some(spec => categoryTargetAvailable(file, spec));
    change.hidden = !canModify;
    change.disabled = !canModify || !canReclassify();
    submenu.replaceChildren();
    for (const spec of categorySpecs) {
        if (!categoryTargetAvailable(file, spec)) continue;
        const count = folderButtons.get(spec.key)?.count.textContent || '0';
        const choice = button(L('common.withDetail', spec.label, count), () => chooseReviewMenuCategory(spec.key), 'link-button');
        choice.dataset.category = spec.key;
        choice.disabled = !canReclassify();
        submenu.append(choice);
    }
    submenu.hidden = !openSubmenu || !submenu.childElementCount;
    change.setAttribute('aria-expanded', String(!submenu.hidden));
    const preview = $('reviewPreviewAction');
    preview.hidden = !canPreviewFile(file);
    preview.disabled = Boolean(previewLoading);
    preview.setAttribute('aria-disabled', String(Boolean(previewLoading)));
    $('reviewDeepMarkAction').hidden = !file.deepEligible;
}

function toggleReviewCategorySubmenu() {
    if (!reviewMenu || $('reviewChangeCategoryAction').disabled) return;
    const submenu = $('reviewCategorySubmenu');
    const open = submenu.hidden;
    reviewMenu.submenuOpen = open;
    submenu.hidden = !open || !submenu.childElementCount;
    $('reviewChangeCategoryAction').setAttribute('aria-expanded', String(!submenu.hidden));
    if (!submenu.hidden) submenu.querySelector('button:not(:disabled)')?.focus({ preventScroll: true });
}

function chooseReviewMenuCategory(categoryKey) {
    const target = reviewMenu;
    const file = target && state.review?.files.get(target.fileId);
    if (!target || !file || file.key !== target.key ||
        !canMoveIdsToCategory([file.id], categorySpecForKey(categoryKey))) return;
    closeReviewMenu(true);
    moveReviewFiles([file.id], categoryKey);
}

function beginReviewPreview() {
    const target = reviewMenu;
    closeReviewMenu(true);
    if (!target || previewLoading || state.view !== 'review' || state.review?.id !== target.reviewId) return;
    const file = state.review.files.get(target.fileId);
    if (!canPreviewFile(file) || file.key !== target.key) return;
    const requestId = ++nextPreviewRequest;
    previewLoading = { requestId, ...target };
    setText($('reviewPreviewMessage'), L('preview.openingFile', file.fileName));
    $('reviewPreviewProgress').hidden = false;
    if (send('reviewPreview', { requestId, reviewId: target.reviewId, fileId: file.id, key: file.key }))
        finishReviewPreview(false, true);
}

function finishReviewPreview(cancel, restoreFocus = false) {
    if (!previewLoading) return;
    const { requestId, fileId, focus } = previewLoading;
    previewLoading = null;
    if (restoreFocus && $('reviewPreviewProgress').contains(document.activeElement))
        (focus?.isConnected ? focus : $(`file-${fileId}`))?.focus({ preventScroll: true });
    $('reviewPreviewProgress').hidden = true;
    if (cancel) send('reviewPreviewCancel', { requestId });
}


$('reviewList').addEventListener('contextmenu', openReviewMenu);
$('reviewList').addEventListener('keydown', event => {
    if (event.key === 'ContextMenu' || (event.shiftKey && event.key === 'F10')) openReviewMenu(event);
});
$('reviewChangeCategoryAction').onclick = toggleReviewCategorySubmenu;
$('reviewContextMenu').addEventListener('keydown', event => {
    const menu = $('reviewContextMenu');
    const submenu = $('reviewCategorySubmenu');
    const change = $('reviewChangeCategoryAction');
    const items = [...menu.querySelectorAll('button:not(:disabled)')].filter(item => !item.hidden && !item.closest('[hidden]'));
    const index = items.indexOf(event.target);
    if ((event.key === 'ArrowDown' || event.key === 'ArrowUp') && index >= 0) {
        event.preventDefault();
        const delta = event.key === 'ArrowDown' ? 1 : -1;
        items[(index + delta + items.length) % items.length]?.focus({ preventScroll: true });
    } else if (event.key === 'ArrowRight' && event.target === change) {
        event.preventDefault();
        toggleReviewCategorySubmenu();
    } else if (event.key === 'ArrowLeft' && submenu.contains(event.target)) {
        event.preventDefault();
        submenu.hidden = true;
        if (reviewMenu) reviewMenu.submenuOpen = false;
        change.setAttribute('aria-expanded', 'false');
        change.focus({ preventScroll: true });
    }
});
$('reviewPreviewAction').onclick = beginReviewPreview;
$('cancelReviewPreview').onclick = () => finishReviewPreview(true, true);
