'use strict';

const categories = new Map([
    ['Lecture', L('category.lecture')], ['Tutorial', L('category.tutorial')], ['Lab', L('category.lab')], ['Assignment', L('category.assignment')], ['Others', L('category.others')]
]);
const views = new Map([
    ['courses', ['coursesView', 'navCourses', 'coursesHeading']],
    ['review', ['reviewView', 'navReview', 'reviewHeading']],
    ['deep', ['deepOrganizeView', 'navDeepOrganize', 'deepOrganizeHeading']],
    ['downloads', ['downloadsView', 'navDownloads', 'downloadHeading']],
    ['settings', ['settingsView', 'navSettings', 'settingsHeading']]
]);
const state = {
    view: 'courses', courses: [], semesterNow: null, semesterTotal: 0, filtersInitialized: false,
    courseId: null, checkedActivities: new Map(), directory: null, session: { status: 'loading' },
    review: null, download: null, overrides: new Map(), picking: false,
    directories: new Map(), directoryPending: new Set(), organizerCached: new Set(), catalogNotice: null, pendingReview: null,
    pendingLibraryStatus: null, pendingLibraryConfiguration: null, libraryRefreshKey: null, libraryCourse: null,
    organizerRequest: null, pendingCoursePreview: null, weekCourse: null, weekRequest: null
};
let nextOrganizerRequest = 0;
let pendingCourseReveal = null;
let courseRevealAnimation = null;

let nextWriteRequest = 0;
let pendingCategory = null;
let pendingPicker = null;

function reset(data) {
    $('courseSearch').value = $('reviewSearch').value = '';
    clearTimeout(pendingCategory?.timer);
    clearTimeout(pendingPicker?.timer);
    pendingCategory = pendingPicker = null;
    resetDeepState(data?.identityGeneration ?? deep.generation);
    closeReviewMenu();
    closeActivityDialog();
    cancelQueuedCoursePreview();
    clearCourseReveal();
    finishReviewPreview(false);
    endReviewDrag();
    clearCategoryDropFeedback();
    setCategoryDrawerOpen(false);
    Object.assign(state, {
        courses: [], semesterNow: null, semesterTotal: 0, filtersInitialized: false, courseId: null,
        checkedActivities: new Map(), directory: null, review: null, download: null, overrides: new Map(), picking: false,
        directories: new Map(), directoryPending: new Set(), organizerCached: new Set(), catalogNotice: null, pendingReview: null,
        pendingLibraryStatus: null, pendingLibraryConfiguration: null, libraryRefreshKey: null, libraryCourse: null,
        session: { status: 'loading' }, organizerRequest: null, weekCourse: null, weekRequest: null
    });
    $('sessionNotice').hidden = true;
    $('reviewList').replaceChildren();
    $('scanFailureList').replaceChildren();
    toast('');
    showCatalogNotice(null);
    if ($('accountDialog').open) $('accountDialog').close();
    if ($('deleteDialog').open) $('deleteDialog').close('cancel');
    if ($('libraryCategoryDialog').open) $('libraryCategoryDialog').close();
    $('libraryLocations').replaceChildren();
    rebuildOrganizerCourses();
    if (state.view !== 'settings') show('courses', false);
    renderOrganizerEntry();
    updateCoursesSurface();
    renderDownload();
}

function working() { return state.download?.status === 'running'; }
function canUseMoodle() { return state.session.hasSession && state.session.status !== 'loading'; }
