// One delegated handler survives Blazor enhanced navigation without retaining a circuit or DOM node.
// Keep href as a real fallback; focus directly so filters and task deep links never change.
const visibleModal = () => [...document.querySelectorAll('[aria-modal="true"]')]
    .find((element) => element.getClientRects().length > 0 &&
        getComputedStyle(element).visibility === 'visible');

// Pointer focus happens before click. Cancel it while a dialog owns focus, including
// custom dialogs without a backdrop; the click guard below also blocks navigation.
document.addEventListener('pointerdown', (event) => {
    const link = event.target.closest?.('a[data-project-skip-target]');
    const modal = link && visibleModal();
    if (modal && !modal.contains(link)) event.preventDefault();
}, true);
document.addEventListener('click', (event) => {
    const link = event.target.closest?.('a[data-project-skip-target]');
    if (!link || event.defaultPrevented || event.button !== 0 ||
        event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;

    const targetId = link.dataset.projectSkipTarget;
    if (targetId !== 'board-filter-search' && targetId !== 'kanban-board-heading') return;
    const target = document.getElementById(targetId) || document.getElementById('project-content');
    if (!target) return;
    event.preventDefault();

    // Never move behind an open modal (including a task loaded from a deep link).
    const modal = visibleModal();
    if (modal && !modal.contains(target)) return;

    // If the target lives inside the collapsible secondary left menu while inert or hidden, expand it first.
    const headerMenu = target.closest('#project-header-menu');
    const targetHidden = Boolean(target.closest('[inert]')) ||
        Boolean(headerMenu && getComputedStyle(headerMenu).visibility === 'hidden');
    if (targetHidden) {
        const isMobile = window.matchMedia('(max-width: 991.98px)').matches;
        const toggleSelector = isMobile
            ? '[data-testid="mobile-toggle-project-header-menu-button"]'
            : '[data-testid="toggle-project-header-menu-button"]';
        const toggle = document.querySelector(toggleSelector);
        if (toggle) toggle.click();

        const deadline = Date.now() + 2000;
        const focusWhenReady = () => {
            const current = document.getElementById(targetId);
            if (current && !current.closest('[inert]') && getComputedStyle(current).visibility !== 'hidden') {
                current.focus();
            } else if (Date.now() < deadline) {
                window.setTimeout(focusWhenReady, 16);
            }
        };
        window.setTimeout(focusWhenReady, 16);
        return;
    }

    target.focus();
}, true);
