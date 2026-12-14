const boundCleanups = new WeakMap();

export async function revealSelection(items, request, focus) {
    // Let the rendered mobile outline's visibility/inert state settle before focusing.
    await new Promise(requestAnimationFrame);
    if (!items?.isConnected || items.dataset.revealRequest !== String(request)) return;
    const row = items.querySelector('.outline-item.is-selected');
    if (!row) return;
    const bounds = items.getBoundingClientRect();
    const target = row.getBoundingClientRect();
    // Scroll this container only. scrollIntoView can also move the board and page.
    items.scrollTo({ top: items.scrollTop + target.top - bounds.top - (items.clientHeight - target.height) / 2,
        behavior: 'instant' });
    if (focus && !items.closest('[inert]')) {
        row.querySelector('button[aria-current="true"]')?.focus({ preventScroll: true });
    }
}

export function bindBoardLink(items) {
    if (!items || boundCleanups.has(items)) return;

    const HIGHLIGHT_DELAY_MS = 50;
    const PHASE_DELAY_MS = 60;
    const POPOVER_DELAY_MS = 280;

    let hoverTimer = null;
    let popoverTimer = null;
    let boardHoverTimer = null;
    let activeRowEl = null;
    let activeTaskId = null;
    let activePopoverSubtaskId = null;
    let activeFeatureIds = [];
    let activeBoardTaskId = null;
    let popoverEl = null;

    const canHover = () => !window.matchMedia || window.matchMedia('(hover: hover)').matches;
    const isDragActive = () => Boolean(document.querySelector('.kanban-ghost, .kanban-chosen'));

    function cssEscape(value) {
        if (typeof CSS !== 'undefined' && typeof CSS.escape === 'function') {
            return CSS.escape(String(value));
        }
        return String(value).replace(/[^a-zA-Z0-9_-]/g, '\\$&');
    }

    function parseIds(csv) {
        return csv ? csv.split(',').map(s => s.trim()).filter(Boolean) : [];
    }

    function clearTimers() {
        if (hoverTimer !== null) {
            clearTimeout(hoverTimer);
            hoverTimer = null;
        }
        if (popoverTimer !== null) {
            clearTimeout(popoverTimer);
            popoverTimer = null;
        }
    }

    function clearBoardHoverTimer() {
        if (boardHoverTimer !== null) {
            clearTimeout(boardHoverTimer);
            boardHoverTimer = null;
        }
    }

    function clearOutlineHighlights() {
        document.querySelectorAll('.outline-item.is-board-linked')
            .forEach(el => el.classList.remove('is-board-linked'));
        document.querySelectorAll('.outline-item.is-hierarchy-linked')
            .forEach(el => el.classList.remove('is-hierarchy-linked'));
    }

    function clearBoardTaskHighlights() {
        document.querySelectorAll('.board-card.is-outline-linked')
            .forEach(el => el.classList.remove('is-outline-linked'));
        activeTaskId = null;
    }

    function clearFeatureHighlights() {
        document.querySelectorAll('.board-card.is-outline-feature-linked')
            .forEach(el => el.classList.remove('is-outline-feature-linked'));
        activeFeatureIds = [];
    }

    function hidePopover() {
        if (popoverEl) {
            popoverEl.hidden = true;
            popoverEl.style.visibility = '';
        }
        activePopoverSubtaskId = null;
    }

    function clearAll() {
        clearTimers();
        clearBoardHoverTimer();
        clearOutlineHighlights();
        clearBoardTaskHighlights();
        clearFeatureHighlights();
        hidePopover();
        activeRowEl = null;
        activeBoardTaskId = null;
    }

    function findBoardCard(taskId) {
        const board = document.querySelector('[data-testid="kanban-board"]');
        if (!board) return null;
        return board.querySelector(`.board-card[data-task-id="${cssEscape(taskId)}"]`);
    }

    function applyOutlineHierarchy(row) {
        clearOutlineHighlights();
        if (!row || !row.isConnected) return;

        row.classList.add('is-board-linked');

        for (const subId of parseIds(row.dataset.ancestorSubtaskIds)) {
            const subEl = items.querySelector(`[data-testid="outline-subtask-${cssEscape(subId)}"]`);
            if (subEl && subEl !== row) subEl.classList.add('is-hierarchy-linked');
        }

        for (const ancTaskId of parseIds(row.dataset.ancestorTaskIds)) {
            const ancEl = items.querySelector(`[data-testid="outline-task-${cssEscape(ancTaskId)}"]`);
            if (ancEl && ancEl !== row) ancEl.classList.add('is-hierarchy-linked');
        }

        const parentTaskId = row.dataset.parentTaskId;
        if (parentTaskId && !row.dataset.childTaskId) {
            const parentTaskEl = items.querySelector(`[data-testid="outline-task-${cssEscape(parentTaskId)}"]`);
            if (parentTaskEl && parentTaskEl !== row) parentTaskEl.classList.add('is-hierarchy-linked');
        }

        for (const fid of parseIds(row.dataset.ancestorFeatureIds)) {
            const featureEl = items.querySelector(`[data-testid="outline-feature-${cssEscape(fid)}"]`);
            if (featureEl && featureEl !== row) featureEl.classList.add('is-hierarchy-linked');
        }
    }

    function inspectBoardCardVisibility(taskId) {
        const board = document.querySelector('[data-testid="kanban-board"]');
        if (!board) {
            return { state: 'no-board', rect: null, columnName: null, text: 'Board view not open' };
        }
        const card = board.querySelector(`.board-card[data-task-id="${cssEscape(taskId)}"]`);
        if (!card) {
            return { state: 'filtered', rect: null, columnName: null, text: 'Hidden by active filter' };
        }
        const col = card.closest('[data-column-status]');
        const heading = col?.querySelector('.kanban-column-header h3');
        const headingLabel = heading
            ? Array.from(heading.childNodes)
                .filter(n => n.nodeType === Node.TEXT_NODE)
                .map(n => n.textContent.trim())
                .filter(Boolean)
                .join(' ')
            : '';
        const colTitle = headingLabel || col?.dataset?.columnStatus || 'board';

        const collapseBtn = col?.querySelector('[data-testid$="-collapse-toggle"]');
        if (collapseBtn?.getAttribute('aria-expanded') === 'false') {
            return { state: 'collapsed', rect: null, columnName: colTitle, text: `Collapsed in ${colTitle} column` };
        }

        const cardRect = card.getBoundingClientRect();
        if (cardRect.width <= 0 || cardRect.height <= 0) {
            return { state: 'offscreen', rect: null, columnName: colTitle, text: `Off-screen in ${colTitle} column` };
        }

        const boardRect = board.getBoundingClientRect();
        const colCards = card.closest('.board-column-cards');
        const colRect = colCards ? colCards.getBoundingClientRect() : boardRect;

        const visibleInBoard =
            cardRect.bottom > Math.max(boardRect.top, colRect.top) + 6 &&
            cardRect.top < Math.min(boardRect.bottom, colRect.bottom) - 6 &&
            cardRect.right > Math.max(boardRect.left, colRect.left) + 6 &&
            cardRect.left < Math.min(boardRect.right, colRect.right) - 6;

        if (!visibleInBoard) {
            return { state: 'offscreen', rect: null, columnName: colTitle, text: `Off-screen in ${colTitle} column` };
        }

        return { state: 'visible', rect: cardRect, columnName: colTitle, text: `Highlighted in ${colTitle}` };
    }

    function ensurePopover() {
        const existing = Array.from(document.querySelectorAll('[data-testid="outline-hover-preview"]'));
        for (const node of existing) {
            if (node === popoverEl && node.isConnected && node._parts) continue;
            node.remove();
        }
        if (popoverEl && popoverEl.isConnected && popoverEl._parts) return popoverEl;

        const root = document.createElement('div');
        root.className = 'outline-hover-preview';
        root.setAttribute('data-testid', 'outline-hover-preview');
        root.setAttribute('role', 'tooltip');
        root.hidden = true;

        const badges = document.createElement('div');
        badges.className = 'outline-hover-preview-badges';

        const stepEl = document.createElement('span');
        stepEl.className = 'outline-hover-badge outline-hover-badge-step';
        const statusEl = document.createElement('span');
        statusEl.className = 'outline-hover-badge outline-hover-badge-status';
        const priorityEl = document.createElement('span');
        priorityEl.className = 'outline-hover-badge outline-hover-badge-priority';
        const blockerEl = document.createElement('span');
        blockerEl.className = 'outline-hover-badge outline-hover-badge-blocked';

        badges.append(stepEl, statusEl, blockerEl, priorityEl);

        const titleEl = document.createElement('div');
        titleEl.className = 'outline-hover-preview-title';
        titleEl.setAttribute('data-testid', 'outline-hover-preview-title');

        const excerptEl = document.createElement('div');
        excerptEl.className = 'outline-hover-preview-excerpt';
        excerptEl.setAttribute('data-testid', 'outline-hover-preview-excerpt');

        const stepsSectionEl = document.createElement('div');
        stepsSectionEl.className = 'outline-hover-preview-steps';
        stepsSectionEl.setAttribute('data-testid', 'outline-hover-preview-steps');
        stepsSectionEl.hidden = true;

        const stepsHeaderEl = document.createElement('div');
        stepsHeaderEl.className = 'outline-hover-preview-steps-header';
        stepsHeaderEl.setAttribute('data-testid', 'outline-hover-preview-steps-header');

        const stepsListEl = document.createElement('div');
        stepsListEl.className = 'outline-hover-preview-steps-list';
        stepsListEl.setAttribute('data-testid', 'outline-hover-preview-steps-list');

        const stepsMoreEl = document.createElement('div');
        stepsMoreEl.className = 'outline-hover-preview-steps-more';
        stepsMoreEl.hidden = true;

        stepsSectionEl.append(stepsHeaderEl, stepsListEl, stepsMoreEl);

        const metaEl = document.createElement('div');
        metaEl.className = 'outline-hover-preview-meta';
        const ownerEl = document.createElement('span');
        ownerEl.className = 'outline-hover-preview-owner';
        const featureEl = document.createElement('span');
        featureEl.className = 'outline-hover-preview-feature';
        metaEl.append(ownerEl, featureEl);

        const boardStateEl = document.createElement('div');
        boardStateEl.className = 'outline-hover-preview-board-state';
        boardStateEl.setAttribute('data-testid', 'outline-hover-preview-board-state');

        root.append(badges, titleEl, excerptEl, stepsSectionEl, metaEl, boardStateEl);
        root._parts = { stepEl, statusEl, priorityEl, blockerEl, titleEl, excerptEl, stepsSectionEl, stepsHeaderEl, stepsListEl, stepsMoreEl, metaEl, ownerEl, featureEl, boardStateEl };
        document.body.appendChild(root);
        popoverEl = root;
        return root;
    }

    function rectsOverlap(a, b, pad = 10) {
        return a.left < b.right + pad &&
               a.right + pad > b.left &&
               a.top < b.bottom + pad &&
               a.bottom + pad > b.top;
    }

    function clamp(val, min, max) {
        return Math.max(min, Math.min(val, max));
    }

    function positionPopover(row, pop, boardVisibility) {
        const vw = window.innerWidth;
        const vh = window.innerHeight;
        const margin = 12;

        pop.style.left = '-9999px';
        pop.style.top = '-9999px';
        pop.style.visibility = 'hidden';
        pop.hidden = false;

        const popW = pop.offsetWidth || 312;
        const popH = pop.offsetHeight || 160;
        const rowRect = row.getBoundingClientRect();
        const outlineEl = items.closest('#project-outline');
        const outlineRight = outlineEl ? outlineEl.getBoundingClientRect().right : rowRect.right;

        let left = outlineRight + 10;
        if (left + popW > vw - margin) {
            left = Math.max(margin, rowRect.left - popW - 10);
        }
        left = clamp(left, margin, Math.max(margin, vw - popW - margin));
        let top = clamp(rowRect.top - 6, margin, Math.max(margin, vh - popH - margin));

        let box = { left, top, right: left + popW, bottom: top + popH };

        if (boardVisibility.state === 'visible' && boardVisibility.rect && rectsOverlap(box, boardVisibility.rect, 10)) {
            const cardRect = boardVisibility.rect;
            const candidates = [
                { left: clamp(cardRect.left, margin, vw - popW - margin), top: cardRect.bottom + 12 },
                { left: clamp(cardRect.left, margin, vw - popW - margin), top: cardRect.top - popH - 12 },
                { left: cardRect.right + 12, top: clamp(cardRect.top, margin, vh - popH - margin) },
                { left: cardRect.left - popW - 12, top: clamp(cardRect.top, margin, vh - popH - margin) }
            ];

            for (const c of candidates) {
                const candidateBox = { left: c.left, top: c.top, right: c.left + popW, bottom: c.top + popH };
                const inViewport =
                    candidateBox.left >= margin &&
                    candidateBox.top >= margin &&
                    candidateBox.right <= vw - margin &&
                    candidateBox.bottom <= vh - margin;
                if (inViewport && !rectsOverlap(candidateBox, cardRect, 8)) {
                    box = candidateBox;
                    break;
                }
            }
        }

        pop.style.left = `${Math.round(box.left)}px`;
        pop.style.top = `${Math.round(box.top)}px`;
        pop.style.visibility = 'visible';
    }

    function parseSteps(taskRow, subtaskRow) {
        const raw = taskRow?.dataset?.previewSteps || '';
        if (raw) {
            try {
                const parsed = JSON.parse(raw);
                if (Array.isArray(parsed) && parsed.length > 0) {
                    return parsed;
                }
            } catch {
                // Fall through to single active step if JSON cannot be parsed.
            }
        }

        const fallbackText = subtaskRow?.dataset?.previewSubtaskText || '';
        if (fallbackText) {
            return [{
                id: subtaskRow.dataset.subtaskId || 'active',
                text: fallbackText,
                done: subtaskRow.dataset.previewSubtaskDone === 'true',
                depth: 0
            }];
        }

        return [];
    }

    function renderPreviewSteps(parts, steps, activeSubtaskId) {
        parts.stepsListEl.textContent = '';
        if (!steps || steps.length === 0) {
            parts.stepsSectionEl.hidden = true;
            parts.stepsMoreEl.hidden = true;
            return;
        }

        parts.stepsSectionEl.hidden = false;
        const doneCount = steps.filter(s => s && s.done).length;
        parts.stepsHeaderEl.textContent = `Steps (${doneCount}/${steps.length})`;

        const MAX_VISIBLE = 5;
        let start = 0;
        const activeIndex = activeSubtaskId !== null
            ? steps.findIndex(s => s && String(s.id) === String(activeSubtaskId))
            : -1;

        if (activeIndex >= 0 && steps.length > MAX_VISIBLE) {
            start = Math.max(0, Math.min(activeIndex - Math.floor(MAX_VISIBLE / 2), steps.length - MAX_VISIBLE));
        }

        const visible = steps.slice(start, start + MAX_VISIBLE);
        for (const item of visible) {
            if (!item) continue;
            const stepItem = document.createElement('div');
            const isActive = activeSubtaskId !== null && String(item.id) === String(activeSubtaskId);
            let cls = 'outline-hover-preview-step';
            if (item.done) cls += ' is-done';
            if (isActive) cls += ' is-active-step';
            stepItem.className = cls;
            stepItem.setAttribute('data-preview-step-id', String(item.id ?? ''));
            if (isActive) {
                stepItem.setAttribute('data-active-step', 'true');
            }
            const depth = Number.isFinite(item.depth) ? Math.min(item.depth, 3) : 0;
            if (depth > 0) {
                stepItem.style.paddingLeft = `${6 + depth * 10}px`;
            }
            const mark = item.done ? '\u2713 ' : '\u25cb ';
            stepItem.textContent = `${mark}${item.text || ''}`;
            parts.stepsListEl.appendChild(stepItem);
        }

        const hiddenCount = steps.length - visible.length;
        if (hiddenCount > 0) {
            parts.stepsMoreEl.hidden = false;
            parts.stepsMoreEl.textContent = `+${hiddenCount} more step${hiddenCount === 1 ? '' : 's'}`;
        } else {
            parts.stepsMoreEl.hidden = true;
            parts.stepsMoreEl.textContent = '';
        }
    }

    function showPopoverForRow(anchorRow, taskRow, taskId, subtaskRow = null) {
        if (!anchorRow.isConnected || !taskRow || !taskRow.isConnected || isDragActive()) return;
        const pop = ensurePopover();
        const parts = pop._parts;

        const step = taskRow.dataset.previewStep || '';
        const status = taskRow.dataset.previewStatus || '';
        const statusKey = taskRow.dataset.previewStatusKey || 'backlog';
        const priority = taskRow.dataset.previewPriority || '';
        const priorityKey = taskRow.dataset.previewPriorityKey || 'low';
        const blockers = Number.parseInt(taskRow.dataset.previewBlockers || '0', 10) || 0;
        const title = taskRow.dataset.previewTitle || '';
        const excerpt = taskRow.dataset.previewExcerpt || '';
        const owner = taskRow.dataset.previewOwner || 'Unassigned';
        const featureName = taskRow.dataset.previewFeature || '';
        const phaseColor = taskRow.dataset.previewPhaseColor || '';

        pop.setAttribute('data-status-key', statusKey);
        if (phaseColor) {
            pop.style.setProperty('--kf-preview-phase-color', phaseColor);
        } else {
            pop.style.removeProperty('--kf-preview-phase-color');
        }

        parts.stepEl.hidden = !step;
        parts.stepEl.textContent = step;

        parts.statusEl.className = `outline-hover-badge outline-hover-badge-status status-${statusKey}`;
        parts.statusEl.textContent = status;

        parts.priorityEl.className = `outline-hover-badge outline-hover-badge-priority priority-${priorityKey}`;
        parts.priorityEl.textContent = priority;

        parts.blockerEl.hidden = blockers <= 0;
        parts.blockerEl.textContent = blockers > 0 ? `${blockers} blocked` : '';

        parts.titleEl.textContent = title;

        parts.excerptEl.hidden = !excerpt;
        parts.excerptEl.textContent = excerpt;

        const activeSubtaskId = subtaskRow?.dataset?.subtaskId || subtaskRow?.dataset?.childTaskId || null;
        activePopoverSubtaskId = activeSubtaskId;
        renderPreviewSteps(parts, parseSteps(taskRow, subtaskRow), activeSubtaskId);

        parts.ownerEl.textContent = owner;
        parts.featureEl.hidden = !featureName;
        parts.featureEl.textContent = featureName ? `· ${featureName}` : '';

        const vis = inspectBoardCardVisibility(taskId);
        parts.boardStateEl.textContent = vis.text;
        parts.boardStateEl.className = `outline-hover-preview-board-state state-${vis.state}`;

        positionPopover(anchorRow, pop, vis);
    }

    function applyBoardTaskHighlight(taskId) {
        clearFeatureHighlights();
        if (activeTaskId !== taskId) {
            clearBoardTaskHighlights();
            activeTaskId = taskId;
        }
        const card = findBoardCard(taskId);
        if (card) {
            card.classList.add('is-outline-linked');
        }
    }

    function applyFeatureHighlight(ids) {
        clearBoardTaskHighlights();
        hidePopover();
        clearFeatureHighlights();
        const board = document.querySelector('[data-testid="kanban-board"]');
        if (!board || ids.length === 0) return;
        activeFeatureIds = ids;
        for (const fid of ids) {
            board.querySelectorAll(`.board-card[data-feature-id="${cssEscape(fid)}"]`)
                .forEach(card => card.classList.add('is-outline-feature-linked'));
        }
    }

    function handleOutlineEnter(row, showIntentDelay) {
        if (isDragActive()) return;
        if (activeRowEl === row && row.isConnected) return;

        activeRowEl = row;
        clearTimers();
        applyOutlineHierarchy(row);

        const outlineKind = row.dataset.outlineKind || '';
        const isChildTask = outlineKind === 'child-task' && Boolean(row.dataset.childTaskId);
        const isLegacySubtask = !isChildTask && (outlineKind === 'subtask' || Boolean(row.dataset.parentTaskId));
        let taskId = null;
        let taskRow = null;
        let stepRow = null;
        let subtaskId = null;

        if (isChildTask) {
            const childTaskId = row.dataset.childTaskId;
            const rootTaskId = row.dataset.rootTaskId || row.dataset.parentTaskId;
            if (findBoardCard(childTaskId)) {
                taskId = childTaskId;
                taskRow = row;
            } else {
                taskId = rootTaskId;
                taskRow = items.querySelector(`[data-testid="outline-task-${cssEscape(rootTaskId)}"]`) || row;
                stepRow = row;
                subtaskId = childTaskId;
            }
        } else if (isLegacySubtask) {
            taskId = row.dataset.parentTaskId;
            taskRow = items.querySelector(`[data-testid="outline-task-${cssEscape(taskId)}"]`);
            stepRow = row;
            subtaskId = row.dataset.subtaskId || null;
        } else {
            taskId = row.dataset.taskId;
            taskRow = row;
        }

        const featureIdsRaw = row.dataset.outlineFeatureIds;

        if (taskId) {
            const sameBoardTask = activeTaskId === taskId;
            const popoverOpen = Boolean(popoverEl && !popoverEl.hidden);

            clearFeatureHighlights();
            if (!sameBoardTask) {
                clearBoardTaskHighlights();
                hidePopover();
            }

            if (sameBoardTask) {
                applyBoardTaskHighlight(taskId);
            } else {
                hoverTimer = setTimeout(() => {
                    hoverTimer = null;
                    applyBoardTaskHighlight(taskId);
                }, showIntentDelay ? HIGHLIGHT_DELAY_MS : 0);
            }

            if (taskRow && (!sameBoardTask || !popoverOpen || activePopoverSubtaskId !== subtaskId)) {
                if (sameBoardTask && popoverOpen) {
                    showPopoverForRow(row, taskRow, taskId, stepRow);
                } else {
                    popoverTimer = setTimeout(() => {
                        popoverTimer = null;
                        showPopoverForRow(row, taskRow, taskId, stepRow);
                    }, showIntentDelay ? POPOVER_DELAY_MS : 180);
                }
            }
            return;
        }

        if (featureIdsRaw) {
            const ids = parseIds(featureIdsRaw);
            clearBoardTaskHighlights();
            hidePopover();
            hoverTimer = setTimeout(() => {
                hoverTimer = null;
                applyFeatureHighlight(ids);
            }, showIntentDelay ? PHASE_DELAY_MS : 0);
            return;
        }

        clearBoardTaskHighlights();
        clearFeatureHighlights();
        hidePopover();
    }

    function onItemsMouseOver(e) {
        if (!canHover() || isDragActive()) return;
        const row = e.target?.closest?.('.outline-item');
        if (!row || !items.contains(row)) return;
        if (e.relatedTarget && row.contains(e.relatedTarget)) return;
        handleOutlineEnter(row, true);
    }

    function onItemsMouseOut(e) {
        const row = e.target?.closest?.('.outline-item');
        if (!row || !items.contains(row)) return;
        if (e.relatedTarget && row.contains(e.relatedTarget)) return;
        const nextRow = e.relatedTarget?.closest?.('.outline-item');
        if (nextRow && items.contains(nextRow)) return;
        clearAll();
    }

    function onItemsMouseLeave() {
        clearAll();
    }

    function onItemsFocusIn(e) {
        if (isDragActive()) return;
        const row = e.target?.closest?.('.outline-item');
        if (!row || !items.contains(row)) return;
        const focusVisible = typeof e.target?.matches === 'function' && e.target.matches(':focus-visible');
        clearTimers();
        activeRowEl = row;
        applyOutlineHierarchy(row);

        const outlineKind = row.dataset.outlineKind || '';
        const isChildTask = outlineKind === 'child-task' && Boolean(row.dataset.childTaskId);
        const isLegacySubtask = !isChildTask && (outlineKind === 'subtask' || Boolean(row.dataset.parentTaskId));
        let taskId = null;
        let taskRow = null;
        let stepRow = null;

        if (isChildTask) {
            const childTaskId = row.dataset.childTaskId;
            const rootTaskId = row.dataset.rootTaskId || row.dataset.parentTaskId;
            if (findBoardCard(childTaskId)) {
                taskId = childTaskId;
                taskRow = row;
            } else {
                taskId = rootTaskId;
                taskRow = items.querySelector(`[data-testid="outline-task-${cssEscape(rootTaskId)}"]`) || row;
                stepRow = row;
            }
        } else if (isLegacySubtask) {
            taskId = row.dataset.parentTaskId;
            taskRow = items.querySelector(`[data-testid="outline-task-${cssEscape(taskId)}"]`);
            stepRow = row;
        } else {
            taskId = row.dataset.taskId;
            taskRow = row;
        }

        const featureIdsRaw = row.dataset.outlineFeatureIds;

        if (taskId) {
            applyBoardTaskHighlight(taskId);
            if (focusVisible && taskRow) {
                popoverTimer = setTimeout(() => {
                    popoverTimer = null;
                    showPopoverForRow(row, taskRow, taskId, stepRow);
                }, 180);
            }
        } else if (featureIdsRaw) {
            applyFeatureHighlight(parseIds(featureIdsRaw));
        }
    }

    function onItemsFocusOut(e) {
        if (e.relatedTarget && items.contains(e.relatedTarget)) return;
        clearAll();
    }

    function onDocumentMouseOver(e) {
        if (!canHover() || isDragActive()) return;
        const card = e.target?.closest?.('[data-testid="kanban-board"] .board-card[data-task-id]');
        if (!card) return;
        if (e.relatedTarget && card.contains(e.relatedTarget)) return;
        const taskId = card.dataset.taskId;
        if (!taskId) return;
        clearBoardHoverTimer();
        clearTimers();
        hidePopover();
        clearBoardTaskHighlights();
        clearFeatureHighlights();
        boardHoverTimer = setTimeout(() => {
            boardHoverTimer = null;
            if (activeBoardTaskId === taskId) return;
            activeBoardTaskId = taskId;
            const outlineRow = items.querySelector(`[data-testid="outline-task-${cssEscape(taskId)}"]`);
            if (outlineRow) {
                applyOutlineHierarchy(outlineRow);
            } else {
                clearOutlineHighlights();
            }
        }, HIGHLIGHT_DELAY_MS);
    }

    function onDocumentMouseOut(e) {
        const card = e.target?.closest?.('[data-testid="kanban-board"] .board-card[data-task-id]');
        if (!card) return;
        if (e.relatedTarget && card.contains(e.relatedTarget)) return;
        clearBoardHoverTimer();
        clearOutlineHighlights();
        activeBoardTaskId = null;
    }

    function onDocumentScroll(e) {
        if (activeRowEl || activeTaskId || activeFeatureIds.length > 0 || (popoverEl && !popoverEl.hidden)) {
            if (items.contains(e.target) || e.target?.closest?.('[data-testid="kanban-board"]')) {
                clearAll();
            }
        }
    }

    function onKeyDown(e) {
        if (e.key === 'Escape') clearAll();
    }

    function onPointerDown() {
        clearAll();
    }

    function onWindowBlur() {
        clearAll();
    }

    items.addEventListener('mouseover', onItemsMouseOver);
    items.addEventListener('mouseout', onItemsMouseOut);
    items.addEventListener('mouseleave', onItemsMouseLeave);
    items.addEventListener('focusin', onItemsFocusIn);
    items.addEventListener('focusout', onItemsFocusOut);
    document.addEventListener('mouseover', onDocumentMouseOver);
    document.addEventListener('mouseout', onDocumentMouseOut);
    document.addEventListener('pointerdown', onPointerDown, true);
    document.addEventListener('scroll', onDocumentScroll, true);
    document.addEventListener('keydown', onKeyDown);
    window.addEventListener('blur', onWindowBlur);

    boundCleanups.set(items, () => {
        clearAll();
        items.removeEventListener('mouseover', onItemsMouseOver);
        items.removeEventListener('mouseout', onItemsMouseOut);
        items.removeEventListener('mouseleave', onItemsMouseLeave);
        items.removeEventListener('focusin', onItemsFocusIn);
        items.removeEventListener('focusout', onItemsFocusOut);
        document.removeEventListener('mouseover', onDocumentMouseOver);
        document.removeEventListener('mouseout', onDocumentMouseOut);
        document.removeEventListener('pointerdown', onPointerDown, true);
        document.removeEventListener('scroll', onDocumentScroll, true);
        document.removeEventListener('keydown', onKeyDown);
        window.removeEventListener('blur', onWindowBlur);
        if (popoverEl && popoverEl.isConnected) {
            popoverEl.remove();
            popoverEl = null;
        }
    });
}

export function unbindBoardLink(items) {
    if (!items) return;
    const cleanup = boundCleanups.get(items);
    if (cleanup) {
        cleanup();
        boundCleanups.delete(items);
    }
}
