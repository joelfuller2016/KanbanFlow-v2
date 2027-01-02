(() => {
    // Enhanced navigation keeps the old page visible while the next response arrives.
    let navigating = false;
    let interactive = null;
    function render() {
        const status = document.getElementById("navigation-loading");
        status.hidden = !navigating && !interactive;
        status.lastElementChild.textContent = interactive === "card" ? "Loading card..." : "Loading...";
    }

    Blazor.addEventListener("enhancednavigationstart", () => {
        navigating = true;
        interactive = null;
        render();
    });
    function reset() {
        navigating = false;
        interactive = null;
        render();
    }
    Blazor.addEventListener("enhancednavigationend", reset);
    window.addEventListener("pageshow", reset);

    window.KanbanFlow.loading = kind => {
        interactive = kind;
        render();
    };
})();
