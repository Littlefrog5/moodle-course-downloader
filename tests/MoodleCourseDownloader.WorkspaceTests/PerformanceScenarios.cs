namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed partial class WorkspaceScenarios
{
    private async Task ReusedReviewRowsAsync()
    {
        Check(await Eval<bool>("""
            (() => {
                const real = state.review, files = [...real.files.values()], sample = files[0];
                const make = () => ({...sample, libraryStatus:{status:'UpdateAvailable', decisionToken:'proof'}, checked:false});
                const old = make(), current = make();
                try {
                    const r = state.review = {...real, checks:new Map(), picked:new Set(), libraryStatus:{checking:false},
                        libraryCourses:real.libraryCourses.map(c => ({...c, rootDirectory:'fixture'})), files:new Map([[old.id,old]])};
                    renderReview();
                    const row = $('reviewList').firstElementChild;
                    r.files.set(current.id, current);
                    r.picked.add(current.id);
                    renderReview();
                    if (!row.isConnected || row.dataset.picked !== 'true') return false;
                    row.querySelector('.library-status-actions button').click();
                    if (current.updateMode !== 'Replace' || !current.checked || old.updateMode || !$("check-"+current.id).checked) return false;
                    const prior = $('reviewList').firstElementChild;
                    r.files.set(current.id, {...current, key:'101:different'});
                    renderReview();
                    return !prior.isConnected;
                } finally { state.review = real; renderReview(); }
            })()
            """), "Reused row updates only the current object; a changed key replaces the row.");
        Console.WriteLine("PASS incremental rows: latest decision, checked/picked sync and changed identity");
    }

    internal async Task MeasureReviewAsync()
    {
        await StartupAndFiltersAsync();
        await Click("#organizeCourse");
        await WaitForReview(4);
        // Measure JS and synchronous layout, not compositor presentation or live network time.
        foreach (int n in new[] { 100, 500, 1000, 5000 })
        {
            string result = await Eval<string>($$"""
                (() => {
                    const r = state.review, sample = [...r.files.values()][0], list = $('reviewList');
                    list.replaceChildren(); // Measure cold insertion, not reuse of the previous size's prefix.
                    void list.offsetHeight;
                    r.files = new Map(Array.from({ length: {{n}} }, (_,i) => [i+1, {...sample, id:i+1,
                        key:`101:${i+1}`, fileName:`Lecture ${i+1}.pdf`, manual:false, needsReview:i%2===0,
                        category:'Others', baseCategory:'Others', checked:true}]));
                    const measure = fn => { const t=performance.now(); fn(); void list.offsetHeight; return +(performance.now()-t).toFixed(2); };
                    const initial = measure(renderReview), updates=[], filters=[], retained=[];
                    for (let i=0;i<3;i++) {
                        const old = [...list.children];
                        r.files.get(1).category = i%2 ? 'Others' : 'Lab';
                        updates.push(measure(renderReview));
                        retained.push(old.filter(row => row.isConnected).length);
                        if (retained.at(-1) !== {{n}}-1) throw Error('unchanged rows were rebuilt');
                        if (!list.firstElementChild.querySelector('.category-cell').textContent.includes(i%2 ? 'Others' : 'Lab')) throw Error('stale category');
                        filters.push(measure(() => changeReviewFilter('pending')));
                        if (list.childElementCount !== {{n}}/2) throw Error('wrong filter count');
                        changeReviewFilter('all'); void list.offsetHeight;
                    }
                    return JSON.stringify({n:{{n}},initial,updates,filters,retained});
                })()
                """, timeoutSeconds: 60);
            Console.WriteLine(result);
        }
    }
}
