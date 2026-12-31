window.KanbanFlow = {
    _boardSortables: [],
    _navSortables: [],
    _outlineMediaQuery: null,
    _outlineMediaQueryHandler: null,
    _outlineObserver: null,
    _observedShell: null,
    _sidebarStorageKey: 'kanbanflow.projectSidebarState.v1',
    _orderModesStorageKey: 'kanbanflow.projectOrderModes.v1',
    _taskPanelWidthStorageKey: 'kanbanflow.taskPanelWidthPx.v1',
    _taskDescHeightStorageKey: 'kanbanflow.taskDescHeightPx.v1',
    _homePortfolioStorageKey: 'kanbanflow.homePortfolioState.v1',

    getHomePortfolioState: function () {
        try {
            var raw = window.localStorage.getItem(this._homePortfolioStorageKey);
            if (!raw) return { groupByCompany: true, collapsedCompanies: [] };
            var parsed = JSON.parse(raw);
            return {
                groupByCompany: parsed && typeof parsed.groupByCompany === 'boolean' ? parsed.groupByCompany : true,
                collapsedCompanies: Array.isArray(parsed && parsed.collapsedCompanies)
                    ? parsed.collapsedCompanies.filter(function (x) { return typeof x === 'string'; })
                    : []
            };
        } catch (_) {
            return { groupByCompany: true, collapsedCompanies: [] };
        }
    },

    setHomePortfolioState: function (groupByCompany, collapsedCompanies) {
        try {
            window.localStorage.setItem(this._homePortfolioStorageKey, JSON.stringify({
                groupByCompany: Boolean(groupByCompany),
                collapsedCompanies: Array.isArray(collapsedCompanies) ? collapsedCompanies : []
            }));
        } catch (_) { }
    },

    focusProjectCardConfigButton: function (projectId) {
        try {
            var btn = document.querySelector('[data-testid="project-card"][data-project-id="' + Number(projectId) + '"] [data-testid="project-card-config-toggle"]');
            if (btn && typeof btn.focus === 'function') btn.focus();
        } catch (_) { }
    },

    getProjectOrderModes: function () {
        try {
            var raw = window.localStorage.getItem(this._orderModesStorageKey);
            if (!raw) return { outlineOrderMode: 'completion', boardOrderMode: 'board' };
            var parsed = JSON.parse(raw);
            return {
                outlineOrderMode: parsed && parsed.outlineOrderMode === 'board' ? 'board' : 'completion',
                boardOrderMode: parsed && parsed.boardOrderMode === 'completion' ? 'completion' : 'board'
            };
        } catch (_) {
            return { outlineOrderMode: 'completion', boardOrderMode: 'board' };
        }
    },

    setProjectOrderModes: function (outlineOrderMode, boardOrderMode) {
        try {
            window.localStorage.setItem(this._orderModesStorageKey, JSON.stringify({
                outlineOrderMode: outlineOrderMode === 'board' ? 'board' : 'completion',
                boardOrderMode: boardOrderMode === 'completion' ? 'completion' : 'board'
            }));
        } catch (_) { }
    },

    getProjectSidebarState: function () {
        try {
            var raw = window.localStorage.getItem(this._sidebarStorageKey);
            if (!raw) return { outlineCollapsed: false, headerMenuOpen: false };
            var parsed = JSON.parse(raw);
            return {
                outlineCollapsed: Boolean(parsed && parsed.outlineCollapsed),
                headerMenuOpen: Boolean(parsed && parsed.headerMenuOpen)
            };
        } catch (_) {
            return { outlineCollapsed: false, headerMenuOpen: false };
        }
    },

    setProjectSidebarState: function (outlineCollapsed, headerMenuOpen) {
        try {
            window.localStorage.setItem(this._sidebarStorageKey, JSON.stringify({
                outlineCollapsed: Boolean(outlineCollapsed),
                headerMenuOpen: Boolean(headerMenuOpen)
            }));
        } catch (_) { }
        this.updateProjectOutlineAccessibility();
    },

    // ── SortableJS ↔ Blazor identity contract (#307) ──
    // Board containers are `.board-column-cards[data-status]`; outline containers are
    // `.feature-tasks[data-feature-id]`; every draggable root owns a positive `data-task-id`.
    // Both .NET callbacks keep their three-argument shapes, but argument 3 is the id of the next
    // TASK after the drop (`0` = append), never Sortable's rendered-child index. A container may
    // render a filtered subset, and the outline also renders non-task subtask siblings, so a DOM
    // position can never be treated as a database position.

    _nextTaskId: function (item) {
        var sibling = item.nextElementSibling;
        while (sibling) {
            var candidate = Number(sibling.dataset && sibling.dataset.taskId);
            if (Number.isInteger(candidate) && candidate > 0) {
                return candidate;
            }
            sibling = sibling.nextElementSibling;
        }
        return 0;
    },

    openRequests: function (panel) {
        if (!panel?.isConnected) return;
        panel.open = true;
        panel.querySelector("summary")?.focus({ preventScroll: true });
        panel.scrollIntoView({ block: "start" });
    },

    isProjectDrawerLayout: function () {
        return (this._outlineMediaQuery || window.matchMedia('(max-width: 991.98px)')).matches;
    },

    updateProjectOutlineAccessibility: function () {
        var shell = document.querySelector('.project-shell');
        if (!shell) {
            return;
        }

        var isMobile = this.isProjectDrawerLayout();
        var setInert = function (el, hidden) {
            if (!el) return;
            if (hidden) {
                el.setAttribute('aria-hidden', 'true');
                el.setAttribute('inert', '');
            } else {
                el.removeAttribute('aria-hidden');
                el.removeAttribute('inert');
            }
        };

        var outline = document.getElementById('project-outline');
        var outlineHidden = isMobile
            ? !shell.classList.contains('outline-open')
            : shell.classList.contains('outline-collapsed');
        setInert(outline, outlineHidden);

        var headerMenu = document.getElementById('project-header-menu');
        var headerMenuHidden = isMobile
            ? !shell.classList.contains('mobile-header-menu-open')
            : !shell.classList.contains('header-menu-open');
        setInert(headerMenu, headerMenuHidden);
    },

    initProjectOutlineAccessibility: function () {
        this.updateProjectOutlineAccessibility();

        if (!this._outlineMediaQuery) {
            this._outlineMediaQuery = window.matchMedia('(max-width: 991.98px)');
            this._outlineMediaQueryHandler = this.updateProjectOutlineAccessibility.bind(this);

            if (this._outlineMediaQuery.addEventListener) {
                this._outlineMediaQuery.addEventListener('change', this._outlineMediaQueryHandler);
            } else if (this._outlineMediaQuery.addListener) {
                this._outlineMediaQuery.addListener(this._outlineMediaQueryHandler);
            }
        }

        var shell = document.querySelector('.project-shell');
        if (shell && this._observedShell !== shell) {
            if (this._outlineObserver) {
                this._outlineObserver.disconnect();
            }
            this._observedShell = shell;
            this._outlineObserver = new MutationObserver(this.updateProjectOutlineAccessibility.bind(this));
            this._outlineObserver.observe(shell, { attributes: true, attributeFilter: ['class'] });
        }
    },

    // ── #294: hand the DOM back to Blazor before telling it anything ──
    //
    // SortableJS physically relocates the dragged node the instant you let go — but every node on
    // these boards is BLAZOR's. Blazor's renderer keeps its own logical-children array per
    // container and never re-reads the DOM, so the moment Sortable moves a card, Blazor's model of
    // the page and the page itself disagree. Its next re-render then patches by that stale model
    // and lands the edits on the wrong nodes: KanbanColumn draws its cards as
    // `@foreach (var item in Items) { @CardTemplate(item) }`, which compiles to one same-sequence
    // REGION per card, so the diff pairs cards POSITIONALLY — card N+1's content is written into
    // the component instance that owns card N's node, and that node is now in another column. Drag
    // one card and a second, untouched card visually teleports after it, while the database stays
    // perfectly correct and a refresh heals the display. Nothing throws. Every server-side test
    // stays green. (Reproduced on BOTH boards — the task board only looked immune because a column
    // with one card is the self-healing case.)
    //
    // So put the node back exactly where Blazor last rendered it, and let the re-render from server
    // truth perform the move. Blazor is the single source of truth and its re-render IS the
    // snap-back — which is also the only way an in-column drop can snap back to a DERIVED order
    // (an Idea has no SortOrder; its column is ordered `Priority desc, CreatedAt desc`, an order
    // the server cannot adopt from a drop). Same approach as vuedraggable/react-sortablejs.
    //
    // Remove the node FIRST, then read `from.children[oldIndex]`: with it out of the way that index
    // is exactly the sibling it originally sat in front of (`undefined` => append at the end). Doing
    // it in that order is what makes a same-container reorder correct too — there the node is still
    // among `from.children` and would skew the index.
    _revertDraggedNode: function (evt) {
        var item = evt.item;
        if (item.parentNode) {
            item.parentNode.removeChild(item);
        }
        evt.from.insertBefore(item, evt.from.children[evt.oldIndex] || null);
    },

    initBoardDragDrop: function (dotNetRef) {
        // Destroy any existing board sortables first
        this._boardSortables.forEach(function (s) { s.destroy(); });
        this._boardSortables = [];

        document.querySelectorAll('.board-column-cards').forEach(function (column) {
            var sortable = new Sortable(column, {
                group: 'board',
                animation: 150,
                ghostClass: 'kanban-ghost',
                dragClass: 'shadow-lg',
                chosenClass: 'kanban-chosen',
                fallbackOnBody: true,
                swapThreshold: 0.65,
                // The description is a tap/select target. Blazor stopPropagation does not
                // reach Sortable's native listener on the column, so exclude it here.
                // preventOnFilter stays false so the excerpt can still be focused and tapped.
                filter: '.board-card-reveal, .board-card-reveal *',
                preventOnFilter: false,
                onEnd: function (evt) {
                    // Read the drop BEFORE undoing it — the revert moves the node, so `evt.to` is
                    // the only record of where the user actually dropped it.
                    var taskId = Number(evt.item.dataset.taskId);
                    var newStatus = evt.to.dataset.status;
                    var beforeTaskId = window.KanbanFlow._nextTaskId(evt.item);
                    // A no-op drop must not spend rank precision; each move halves the interval
                    // between neighbours and the space is finite ("No ordering space remains").
                    var unmoved = evt.to === evt.from && evt.newIndex === evt.oldIndex;
                    window.KanbanFlow._revertDraggedNode(evt);
                    if (unmoved || !Number.isInteger(taskId) || taskId <= 0 || !newStatus) {
                        return;
                    }
                    dotNetRef.invokeMethodAsync('OnCardMoved', taskId, newStatus, beforeTaskId)
                        .catch(function () { /* circuit disconnected — DOM already canonical */ });
                }
            });
            this._boardSortables.push(sortable);
        }.bind(this));
    },

    initLeftNavDragDrop: function (dotNetRef) {
        // Destroy any existing nav sortables first
        this._navSortables.forEach(function (s) { s.destroy(); });
        this._navSortables = [];

        document.querySelectorAll('.feature-tasks').forEach(function (container) {
            var sortable = new Sortable(container, {
                group: 'tasks',
                animation: 150,
                ghostClass: 'kanban-ghost',
                chosenClass: 'kanban-chosen',
                fallbackOnBody: true,
                // `.feature-tasks` also contains expanded subtask siblings. Only task roots
                // participate in this Sortable; _nextTaskId likewise skips non-task siblings.
                draggable: '[data-task-id]',
                onEnd: function (evt) {
                    // Same contract as the board (#294): the outline's task lists are Blazor's DOM
                    // too, and OnTaskReordered re-renders them from the server. Hand the node back
                    // before invoking .NET.
                    var taskId = Number(evt.item.dataset.taskId);
                    var newFeatureId = Number(evt.to.dataset.featureId);
                    var beforeTaskId = window.KanbanFlow._nextTaskId(evt.item);
                    var unmoved = evt.to === evt.from && evt.newIndex === evt.oldIndex;
                    window.KanbanFlow._revertDraggedNode(evt);
                    if (unmoved || !Number.isInteger(taskId) || taskId <= 0
                        || !Number.isInteger(newFeatureId) || newFeatureId <= 0) {
                        return;
                    }
                    dotNetRef.invokeMethodAsync('OnTaskReordered', taskId, newFeatureId, beforeTaskId)
                        .catch(function () { /* circuit disconnected — DOM already canonical */ });
                }
            });
            this._navSortables.push(sortable);
        }.bind(this));
    },

    destroySortables: function () {
        this._boardSortables.forEach(function (s) { s.destroy(); });
        this._navSortables.forEach(function (s) { s.destroy(); });
        this._boardSortables = [];
        this._navSortables = [];
    },

    focusTaskCard: function (taskId) {
        var selector = '[data-testid="board-card-' + taskId + '-title"]';
        var taskButton = document.querySelector(selector) ||
            document.querySelector('[data-testid="fleet-card-' + taskId + '"]') ||
            document.querySelector('[data-testid="fleet-action"]');
        if (taskButton) {
            taskButton.focus({ preventScroll: !taskButton.closest('[data-testid="fleet-dashboard"]') });
            return;
        }

        var board = document.querySelector('[data-testid="kanban-board"], .kanban-board, .board-column-cards');
        if (board) {
            if (!board.hasAttribute('tabindex')) {
                board.setAttribute('tabindex', '-1');
            }
            board.focus({ preventScroll: true });
        }
    },

    // Prevent link clicks inside an EditableMarkdown read-surface from bubbling up to the
    // wrapper's @onclick (which would wrongly enter edit mode). Called by EditableMarkdown after
    // each read-mode render so new <a> elements picked up by Markdig are also covered. The
    // sentinel property (_kfLinkInit) keeps the listener from being attached twice to the same
    // element if Blazor preserves the node across re-renders.
    //
    // Enter on a focused <a> causes the browser to synthesize a click — that click is what this
    // listener intercepts. A separate keydown listener is not needed: the read wrapper exposes its
    // edit action via a sibling <button>, not a keydown handler on the content div, so a keydown
    // that bubbles past an <a> finds no handler and causes no harm.
    initMarkdownEditable: function (el) {
        if (!el) return;
        el.querySelectorAll('a[href]').forEach(function (a) {
            if (!a._kfLinkInit) {
                a._kfLinkInit = true;
                a.addEventListener('click', function (e) { e.stopPropagation(); });
            }
        });
    },

    // Exact-line tracking + anchor-interpolated bidirectional scroll synchronization
    // between the Markdown editor and Live preview panes.
    initMarkdownSplitScrollSync: function (container) {
        if (!container || container._kfSplitScrollInit) return;
        var editor = container.querySelector('.markdown-split-textarea');
        var preview = container.querySelector('.markdown-split-preview-body');
        var grid = container.querySelector('.markdown-split-grid');
        var lineBadge = container.querySelector('.markdown-split-line-badge');
        if (!editor || !preview) return;

        container._kfSplitScrollInit = true;

        var driver = null;
        var lastDrivenAt = 0;
        var LOCK_MS = 80;
        var activeEl = null;
        var lastScrolledLine = null;
        var rafPending = false;
        var rafScroll = false;

        function getCaretLine() {
            var pos = Math.min(editor.selectionStart || 0, editor.value.length);
            var line = 1;
            for (var i = 0; i < pos; i++) {
                if (editor.value.charCodeAt(i) === 10) line++;
            }
            return line;
        }

        function getTotalLines() {
            var val = editor.value || '';
            var lines = 1;
            for (var i = 0; i < val.length; i++) {
                if (val.charCodeAt(i) === 10) lines++;
            }
            return lines;
        }

        function getOffsetTopWithin(el) {
            return el.getBoundingClientRect().top - preview.getBoundingClientRect().top + preview.scrollTop;
        }

        function getDepth(el) {
            var depth = 0;
            var cur = el;
            while (cur && cur !== preview) {
                depth++;
                cur = cur.parentElement;
            }
            return depth;
        }

        function collectLineElements() {
            var nodes = preview.querySelectorAll('[data-kf-line]');
            var items = [];
            for (var i = 0; i < nodes.length; i++) {
                var el = nodes[i];
                var start = parseInt(el.getAttribute('data-kf-line'), 10);
                if (isNaN(start) || start <= 0) continue;
                var rawEnd = parseInt(el.getAttribute('data-kf-line-end') || '', 10);
                var end = (!isNaN(rawEnd) && rawEnd >= start) ? rawEnd : start;
                items.push({ el: el, start: start, end: end, depth: getDepth(el) });
            }
            return items;
        }

        function findElementForLine(line, items) {
            if (!items.length) return null;
            var bestMatch = null;
            var bestPreceding = null;

            for (var i = 0; i < items.length; i++) {
                var item = items[i];
                if (line >= item.start && line <= item.end) {
                    var span = item.end - item.start;
                    var bestSpan = bestMatch ? (bestMatch.end - bestMatch.start) : Infinity;
                    if (!bestMatch || span < bestSpan || (span === bestSpan && item.depth > bestMatch.depth)) {
                        bestMatch = item;
                    }
                }
                if (item.start <= line) {
                    if (!bestPreceding || item.start > bestPreceding.start
                        || (item.start === bestPreceding.start && item.depth > bestPreceding.depth)) {
                        bestPreceding = item;
                    }
                }
            }

            return bestMatch || bestPreceding || items[0];
        }

        function buildScrollAnchors(items, totalLines, previewMax) {
            var sorted = items.slice().sort(function (a, b) {
                return a.start !== b.start ? a.start - b.start : a.depth - b.depth;
            });

            var anchors = [{ line: 1, top: 0 }];
            var lastTop = 0;
            for (var i = 0; i < sorted.length; i++) {
                var item = sorted[i];
                var rawTop = getOffsetTopWithin(item.el);
                var clamped = Math.max(lastTop, Math.min(previewMax, rawTop));
                var lastAnchor = anchors[anchors.length - 1];
                if (item.start === lastAnchor.line) {
                    lastAnchor.top = Math.min(lastAnchor.top, clamped);
                } else {
                    anchors.push({ line: item.start, top: clamped });
                }
                lastTop = clamped;
            }

            if (totalLines > anchors[anchors.length - 1].line) {
                anchors.push({ line: totalLines, top: previewMax });
            } else if (anchors.length > 0) {
                anchors[anchors.length - 1].top = Math.max(anchors[anchors.length - 1].top, previewMax);
            }

            return anchors;
        }

        function lineToScrollTop(line, anchors, previewMax) {
            if (!anchors.length) return 0;
            if (line <= anchors[0].line) return anchors[0].top;
            var last = anchors[anchors.length - 1];
            if (line >= last.line) return previewMax;

            for (var i = 0; i < anchors.length - 1; i++) {
                var a = anchors[i];
                var b = anchors[i + 1];
                if (line >= a.line && line <= b.line) {
                    var span = Math.max(1, b.line - a.line);
                    var t = (line - a.line) / span;
                    return a.top + t * (b.top - a.top);
                }
            }
            return previewMax;
        }

        function scrollTopToLine(top, anchors, totalLines) {
            if (!anchors.length) return 1;
            if (top <= anchors[0].top) return anchors[0].line;
            var last = anchors[anchors.length - 1];
            if (top >= last.top) return totalLines;

            for (var i = 0; i < anchors.length - 1; i++) {
                var a = anchors[i];
                var b = anchors[i + 1];
                if (top >= a.top && top <= b.top) {
                    var span = b.top - a.top;
                    if (span <= 0) return a.line;
                    var t = (top - a.top) / span;
                    return a.line + t * (b.line - a.line);
                }
            }
            return totalLines;
        }

        function setActiveHighlight(el) {
            if (activeEl && activeEl !== el) {
                activeEl.classList.remove('kf-preview-active-line');
            }
            activeEl = el || null;
            if (activeEl) {
                activeEl.classList.add('kf-preview-active-line');
            }
        }

        function syncActiveLine(scrollIntoView) {
            var caretLine = getCaretLine();
            if (lineBadge) {
                lineBadge.textContent = 'Line ' + caretLine;
            }

            var items = collectLineElements();
            var matched = findElementForLine(caretLine, items);
            setActiveHighlight(matched ? matched.el : null);

            if (!matched || (grid && !grid.classList.contains('mode-split'))) return;

            var previewMax = Math.max(0, preview.scrollHeight - preview.clientHeight);
            if (previewMax <= 0) return;

            var elTop = getOffsetTopWithin(matched.el);
            var outOfComfortBand = elTop < (preview.scrollTop + 16) || elTop > (preview.scrollTop + preview.clientHeight - 48);

            if (scrollIntoView && (caretLine !== lastScrolledLine || outOfComfortBand)) {
                lastScrolledLine = caretLine;
                var desiredTop = Math.max(0, Math.min(previewMax, Math.round(elTop - preview.clientHeight * 0.3)));
                driver = 'editor';
                lastDrivenAt = performance.now();
                preview.scrollTop = desiredTop;
            }
        }

        function scheduleLineSync(scrollIntoView) {
            rafScroll = rafScroll || !!scrollIntoView;
            if (rafPending) return;
            rafPending = true;
            requestAnimationFrame(function () {
                rafPending = false;
                var doScroll = rafScroll;
                rafScroll = false;
                syncActiveLine(doScroll);
            });
        }

        editor.addEventListener('keyup', function () { scheduleLineSync(true); });
        editor.addEventListener('click', function () { scheduleLineSync(true); });
        editor.addEventListener('select', function () { scheduleLineSync(true); });
        editor.addEventListener('input', function () { scheduleLineSync(true); });

        editor.addEventListener('scroll', function () {
            if (grid && !grid.classList.contains('mode-split')) return;

            var now = performance.now();
            if (driver && driver !== 'editor' && (now - lastDrivenAt) < LOCK_MS) return;

            var editorMax = editor.scrollHeight - editor.clientHeight;
            var previewMax = preview.scrollHeight - preview.clientHeight;
            if (editorMax <= 0 || previewMax <= 0) return;

            var totalLines = getTotalLines();
            var ratio = Math.max(0, Math.min(1, editor.scrollTop / editorMax));
            var items = collectLineElements();

            var targetTop;
            if (items.length > 0 && totalLines > 1) {
                var approxLine = 1 + ratio * (totalLines - 1);
                var anchors = buildScrollAnchors(items, totalLines, previewMax);
                targetTop = lineToScrollTop(approxLine, anchors, previewMax);
            } else {
                targetTop = ratio * previewMax;
            }

            driver = 'editor';
            lastDrivenAt = now;
            preview.scrollTop = Math.round(Math.max(0, Math.min(previewMax, targetTop)));
        }, { passive: true });

        preview.addEventListener('scroll', function () {
            if (grid && !grid.classList.contains('mode-split')) return;

            var now = performance.now();
            if (driver && driver !== 'preview' && (now - lastDrivenAt) < LOCK_MS) return;

            var editorMax = editor.scrollHeight - editor.clientHeight;
            var previewMax = preview.scrollHeight - preview.clientHeight;
            if (editorMax <= 0 || previewMax <= 0) return;

            var totalLines = getTotalLines();
            var items = collectLineElements();
            var targetTop;
            if (items.length > 0 && totalLines > 1) {
                var anchors = buildScrollAnchors(items, totalLines, previewMax);
                var approxLine = scrollTopToLine(preview.scrollTop, anchors, totalLines);
                var ratio = Math.max(0, Math.min(1, (approxLine - 1) / Math.max(1, totalLines - 1)));
                targetTop = ratio * editorMax;
            } else {
                var fallbackRatio = Math.max(0, Math.min(1, preview.scrollTop / previewMax));
                targetTop = fallbackRatio * editorMax;
            }

            driver = 'preview';
            lastDrivenAt = now;
            editor.scrollTop = Math.round(Math.max(0, Math.min(editorMax, targetTop)));
        }, { passive: true });

        var observer = new MutationObserver(function () {
            scheduleLineSync(false);
        });
        observer.observe(preview, { childList: true, subtree: true });

        syncActiveLine(false);
    },

    destroyProjectOutlineAccessibility: function () {
        if (this._outlineObserver) {
            this._outlineObserver.disconnect();
            this._outlineObserver = null;
        }
        this._observedShell = null;

        if (this._outlineMediaQuery && this._outlineMediaQueryHandler) {
            if (this._outlineMediaQuery.removeEventListener) {
                this._outlineMediaQuery.removeEventListener('change', this._outlineMediaQueryHandler);
            } else if (this._outlineMediaQuery.removeListener) {
                this._outlineMediaQuery.removeListener(this._outlineMediaQueryHandler);
            }
        }

        this._outlineMediaQuery = null;
        this._outlineMediaQueryHandler = null;
    },

    // ── Accessible modal dialogs (#166): focus-trap + Esc + focus restore ──
    _dialogFocusables: function (dialog) {
        // Visible-and-focusable filter. Use getClientRects() rather than offsetParent:
        // offsetParent is null for position:fixed elements (the .modal is fixed), which would
        // wrongly exclude them. getClientRects() is empty only when the element isn't rendered
        // (e.g. display:none while the dialog is closed).
        return Array.prototype.slice.call(dialog.querySelectorAll(
            'a[href]:not([tabindex="-1"]), button:not([disabled]):not([tabindex="-1"]), input:not([disabled]):not([tabindex="-1"]), select:not([disabled]):not([tabindex="-1"]), textarea:not([disabled]):not([tabindex="-1"]), [tabindex]:not([tabindex="-1"])'
        )).filter(function (el) { return el.getClientRects().length > 0; });
    },

    initDialog: function (dialog, dotNetRef, options) {
        if (!dialog) {
            return;
        }
        options = options || {};
        // Remember the opener so focus can be restored when the dialog closes. Capture only
        // once per open (cleared in destroyDialog) so a re-init can't overwrite it with an
        // element inside the dialog.
        if (!dialog._kfOpener) {
            dialog._kfOpener = document.activeElement;
        }

        var preferred = options.focusContainer ? dialog : dialog.querySelector('[data-dialog-autofocus]');
        var focusables = this._dialogFocusables(dialog);
        (preferred || focusables[0] || dialog).focus({ preventScroll: true });

        if (dialog._kfKeydown) {
            (dialog._kfKeydownTarget || dialog).removeEventListener('keydown', dialog._kfKeydown, !!dialog._kfKeydownCapture);
        }
        dialog._kfKeydown = function (event) {
            if (event.key === 'Escape') {
                // EditableMarkdown owns Escape while its textarea is active: it discards only
                // that field's draft and restores read mode. This native dialog listener runs
                // before Blazor's delegated key handler, so closing here would discard the whole
                // form before the component can handle the key.
                var target = event.target;
                if (target && target.matches && target.matches('[data-kf-escape-discard]')) {
                    return;
                }
                event.preventDefault();
                // A dialog opened inside another dialog (the file viewer inside the task panel)
                // keeps the outer dialog's document-level listener from closing it as well.
                if (options.stopPropagation) {
                    event.stopPropagation();
                }
                if (dotNetRef) {
                    dotNetRef.invokeMethodAsync('CloseFromJs').catch(function () { /* component/circuit disposed */ });
                }
                return;
            }
            if (event.key !== 'Tab') {
                return;
            }
            if (options.stopPropagation) {
                event.stopPropagation();
            }
            // Trap Tab within the dialog (wrap at the first/last focusable).
            var f = window.KanbanFlow._dialogFocusables(dialog);
            if (f.length === 0) {
                event.preventDefault();
                dialog.focus({ preventScroll: true });
                return;
            }
            var first = f[0];
            var last = f[f.length - 1];
            if (document.activeElement === dialog) {
                event.preventDefault();
                (event.shiftKey ? last : first).focus();
            } else if (!dialog.contains(document.activeElement)) {
                event.preventDefault();
                (event.shiftKey ? last : first).focus();
            } else if (event.shiftKey && document.activeElement === first) {
                event.preventDefault();
                last.focus();
            } else if (!event.shiftKey && document.activeElement === last) {
                event.preventDefault();
                first.focus();
            }
        };
        dialog._kfKeydownTarget = options.documentKeydown ? document : dialog;
        // capture: a dialog opened over another document-level dialog (the file viewer over the
        // task panel) handles Escape and Tab first, even when focus has dropped to the body.
        dialog._kfKeydownCapture = !!options.capture;
        dialog._kfKeydownTarget.addEventListener('keydown', dialog._kfKeydown, dialog._kfKeydownCapture);
    },

    destroyDialog: function (dialog) {
        if (!dialog) {
            return;
        }
        if (dialog._kfKeydown) {
            (dialog._kfKeydownTarget || dialog).removeEventListener('keydown', dialog._kfKeydown, !!dialog._kfKeydownCapture);
            dialog._kfKeydown = null;
            dialog._kfKeydownTarget = null;
            dialog._kfKeydownCapture = false;
        }
        var opener = dialog._kfOpener;
        dialog._kfOpener = null;
        if (opener && typeof opener.focus === 'function') {
            opener.focus({ preventScroll: true });
        }
    },

    _columnLayoutAbort: null,
    _draggingColumnStatus: null,
    _columnResizing: false,

    initBoardColumnLayout: function () {
        var self = this;
        if (self._columnResizing || self._draggingColumnStatus) {
            return;
        }
        var board = document.querySelector('[data-testid="kanban-board"]');
        if (!board) {
            return;
        }

        if (self._columnLayoutAbort) {
            self._columnLayoutAbort.abort();
        }
        var ac = new AbortController();
        self._columnLayoutAbort = ac;
        var signal = ac.signal;

        var storageKey = 'kf:board-layout:' + window.location.pathname;
        var MIN_WIDTH = 220;
        var MAX_WIDTH = 720;

        function clampWidth(value) {
            var num = Number(value);
            if (!Number.isFinite(num)) {
                return null;
            }
            return Math.max(MIN_WIDTH, Math.min(MAX_WIDTH, Math.round(num)));
        }

        function loadLayout() {
            try {
                var raw = window.localStorage.getItem(storageKey);
                if (!raw) {
                    return { widths: {}, order: [] };
                }
                var parsed = JSON.parse(raw);
                return {
                    widths: (parsed && typeof parsed.widths === 'object' && parsed.widths !== null) ? parsed.widths : {},
                    order: Array.isArray(parsed && parsed.order) ? parsed.order.map(String) : []
                };
            } catch (e) {
                return { widths: {}, order: [] };
            }
        }

        var saved = loadLayout();

        function persistLayout() {
            try {
                var hasWidths = Object.keys(saved.widths).length > 0;
                var hasOrder = saved.order.length > 0;
                if (!hasWidths && !hasOrder) {
                    window.localStorage.removeItem(storageKey);
                } else {
                    window.localStorage.setItem(storageKey, JSON.stringify(saved));
                }
            } catch (e) { /* storage unavailable or quota exceeded */ }
        }

        function getOrderedStatuses() {
            var cols = Array.prototype.slice.call(board.querySelectorAll('[data-column-status]'));
            return cols.map(function (col, domIndex) {
                var status = col.getAttribute('data-column-status');
                var idx = saved.order.indexOf(status);
                return {
                    status: status,
                    order: idx >= 0 ? idx : (saved.order.length + domIndex),
                    domIndex: domIndex
                };
            }).sort(function (a, b) {
                return a.order - b.order || a.domIndex - b.domIndex;
            }).map(function (item) {
                return item.status;
            });
        }

        function updateResetButton() {
            var resetBtn = document.querySelector('[data-testid="kanban-reset-columns"]');
            if (!resetBtn) {
                return;
            }
            var hasCustomWidths = Object.keys(saved.widths).length > 0;
            var hasCustomOrder = saved.order.length > 0;
            resetBtn.hidden = !(hasCustomWidths || hasCustomOrder);
        }

        function applyLayout() {
            var cols = Array.prototype.slice.call(board.querySelectorAll('[data-column-status]'));
            var hasOrder = saved.order.length > 0;
            cols.forEach(function (col, domIndex) {
                var status = col.getAttribute('data-column-status');
                var w = saved.widths ? clampWidth(saved.widths[status]) : null;
                if (w !== null) {
                    col.style.setProperty('--kf-col-width', w + 'px');
                } else {
                    col.style.removeProperty('--kf-col-width');
                }

                if (hasOrder) {
                    var idx = saved.order.indexOf(status);
                    col.style.order = String(idx >= 0 ? idx : (saved.order.length + domIndex));
                } else {
                    col.style.removeProperty('order');
                }
            });
            updateResetButton();
        }

        applyLayout();

        var resetBtn = document.querySelector('[data-testid="kanban-reset-columns"]');
        if (resetBtn) {
            resetBtn.addEventListener('click', function () {
                saved = { widths: {}, order: [] };
                persistLayout();
                applyLayout();
            }, { signal: signal });
        }

        function clearDropIndicators() {
            var cols = board.querySelectorAll('[data-column-status]');
            for (var i = 0; i < cols.length; i++) {
                cols[i].classList.remove('kanban-column-drop-before', 'kanban-column-drop-after');
            }
        }

        // Excel-style edge resizing
        var resizers = board.querySelectorAll('[data-column-resizer]');
        for (var i = 0; i < resizers.length; i++) {
            (function (resizer) {
                resizer.addEventListener('dblclick', function (e) {
                    e.preventDefault();
                    e.stopPropagation();
                    var col = resizer.closest('[data-column-status]');
                    if (!col) {
                        return;
                    }
                    var status = col.getAttribute('data-column-status');
                    if (saved.widths && status in saved.widths) {
                        delete saved.widths[status];
                        persistLayout();
                        applyLayout();
                    }
                }, { signal: signal });

                resizer.addEventListener('pointerdown', function (e) {
                    if (e.button !== 0) {
                        return;
                    }
                    var col = resizer.closest('[data-column-status]');
                    if (!col || col.classList.contains('kanban-column-collapsed')) {
                        return;
                    }
                    e.preventDefault();
                    e.stopPropagation();

                    var status = col.getAttribute('data-column-status');
                    var startX = e.clientX;
                    var startWidth = col.getBoundingClientRect().width;
                    var currentWidth = clampWidth(startWidth) || 320;

                    self._columnResizing = true;
                    col.classList.add('kanban-column-resizing');
                    document.body.classList.add('kanban-resizing-columns');

                    var dragAc = new AbortController();
                    signal.addEventListener('abort', function () { dragAc.abort(); }, { once: true });

                    function finishResize() {
                        dragAc.abort();
                        self._columnResizing = false;
                        col.classList.remove('kanban-column-resizing');
                        document.body.classList.remove('kanban-resizing-columns');
                        saved.widths[status] = currentWidth;
                        persistLayout();
                        updateResetButton();
                    }

                    window.addEventListener('pointermove', function (moveEv) {
                        var delta = moveEv.clientX - startX;
                        var next = clampWidth(startWidth + delta);
                        if (next !== null) {
                            currentWidth = next;
                            col.style.setProperty('--kf-col-width', currentWidth + 'px');
                        }
                    }, { signal: dragAc.signal });

                    window.addEventListener('pointerup', finishResize, { signal: dragAc.signal });
                    window.addEventListener('pointercancel', finishResize, { signal: dragAc.signal });
                }, { signal: signal });
            })(resizers[i]);
        }

        // Column header drag reordering
        var headers = board.querySelectorAll('[data-column-drag-handle]');
        for (var j = 0; j < headers.length; j++) {
            (function (header) {
                header.addEventListener('pointerdown', function (e) {
                    if (e.target && e.target.closest && e.target.closest('button, a, input, select, .kanban-column-resizer')) {
                        header.setAttribute('draggable', 'false');
                        var restore = function () {
                            header.setAttribute('draggable', 'true');
                        };
                        window.addEventListener('pointerup', restore, { once: true, signal: signal });
                        window.addEventListener('pointercancel', restore, { once: true, signal: signal });
                    } else {
                        header.setAttribute('draggable', 'true');
                    }
                }, { signal: signal });

                header.addEventListener('dragstart', function (e) {
                    if (self._columnResizing || (e.target && e.target.closest && e.target.closest('button, a, input, select, .kanban-column-resizer'))) {
                        e.preventDefault();
                        return;
                    }
                    var status = header.getAttribute('data-column-drag-handle');
                    var col = header.closest('[data-column-status]');
                    if (!status || !col) {
                        e.preventDefault();
                        return;
                    }
                    self._draggingColumnStatus = status;
                    col.classList.add('kanban-column-dragging');
                    if (e.dataTransfer) {
                        e.dataTransfer.effectAllowed = 'move';
                        try {
                            e.dataTransfer.setData('application/x-kanban-column', status);
                        } catch (err) { /* ignore restricted dataTransfer */ }
                    }
                }, { signal: signal });

                header.addEventListener('dragend', function () {
                    self._draggingColumnStatus = null;
                    var cols = board.querySelectorAll('[data-column-status]');
                    for (var k = 0; k < cols.length; k++) {
                        cols[k].classList.remove('kanban-column-dragging');
                    }
                    clearDropIndicators();
                }, { signal: signal });
            })(headers[j]);
        }

        board.addEventListener('dragover', function (e) {
            if (!self._draggingColumnStatus) {
                return;
            }
            var targetCol = e.target && e.target.closest ? e.target.closest('[data-column-status]') : null;
            if (!targetCol) {
                clearDropIndicators();
                return;
            }
            var targetStatus = targetCol.getAttribute('data-column-status');
            if (!targetStatus || targetStatus === self._draggingColumnStatus) {
                clearDropIndicators();
                return;
            }
            e.preventDefault();
            if (e.dataTransfer) {
                e.dataTransfer.dropEffect = 'move';
            }
            var rect = targetCol.getBoundingClientRect();
            var dropBefore = e.clientX < (rect.left + rect.width / 2);
            clearDropIndicators();
            targetCol.classList.add(dropBefore ? 'kanban-column-drop-before' : 'kanban-column-drop-after');
        }, { signal: signal });

        board.addEventListener('dragleave', function (e) {
            if (!self._draggingColumnStatus) {
                return;
            }
            if (!e.relatedTarget || !board.contains(e.relatedTarget)) {
                clearDropIndicators();
            }
        }, { signal: signal });

        board.addEventListener('drop', function (e) {
            var dragStatus = self._draggingColumnStatus;
            if (!dragStatus) {
                return;
            }
            var targetCol = e.target && e.target.closest ? e.target.closest('[data-column-status]') : null;
            clearDropIndicators();
            if (!targetCol) {
                self._draggingColumnStatus = null;
                return;
            }
            var targetStatus = targetCol.getAttribute('data-column-status');
            if (!targetStatus || targetStatus === dragStatus) {
                self._draggingColumnStatus = null;
                return;
            }
            e.preventDefault();
            var rect = targetCol.getBoundingClientRect();
            var dropBefore = e.clientX < (rect.left + rect.width / 2);
            var current = getOrderedStatuses().filter(function (s) { return s !== dragStatus; });
            var targetIdx = current.indexOf(targetStatus);
            if (targetIdx >= 0) {
                var insertIdx = dropBefore ? targetIdx : targetIdx + 1;
                current.splice(insertIdx, 0, dragStatus);
                saved.order = current;
                persistLayout();
                applyLayout();
            }
            self._draggingColumnStatus = null;
        }, { signal: signal });
    },

    destroyBoardColumnLayout: function () {
        if (this._columnLayoutAbort) {
            this._columnLayoutAbort.abort();
            this._columnLayoutAbort = null;
        }
        this._draggingColumnStatus = null;
        this._columnResizing = false;
        document.body.classList.remove('kanban-resizing-columns');
    },

    initWikiAnchorNavigation: function () {
        if (this._wikiAnchorNavInitialized) {
            return;
        }
        this._wikiAnchorNavInitialized = true;
        var self = this;

        document.addEventListener('click', function (e) {
            var target = e.target;
            var link = target && target.closest ? target.closest('.project-wiki-content a[href]') : null;
            if (!link) return;

            var href = link.getAttribute('href') || '';
            if (href.charAt(0) === '#') {
                e.preventDefault();
                e.stopPropagation();
                if (self.scrollToWikiHash(href)) {
                    try {
                        history.replaceState(null, '', window.location.pathname + window.location.search + href);
                    } catch (_) { }
                }
                return;
            }

            if (href.indexOf('/api/') === 0) {
                link.setAttribute('data-enhance-nav', 'false');
                if (!link.getAttribute('target')) {
                    link.setAttribute('target', '_blank');
                    link.setAttribute('rel', 'noopener');
                }
                e.stopPropagation();
                return;
            }

            if (/^https?:\/\//i.test(href) && link.hostname && link.hostname !== window.location.hostname) {
                if (!link.getAttribute('target')) {
                    link.setAttribute('target', '_blank');
                    link.setAttribute('rel', 'noopener noreferrer');
                }
                e.stopPropagation();
            }
        }, true);
    },

    scrollToWikiHash: function (rawHash) {
        var hash = typeof rawHash === 'string' ? rawHash : window.location.hash;
        if (!hash || hash.length <= 1) {
            return false;
        }

        var rawId = hash.charAt(0) === '#' ? hash.slice(1) : hash;
        var id = rawId;
        try {
            id = decodeURIComponent(rawId);
        } catch (_) { }

        if (!id) {
            return false;
        }

        var container = document.querySelector('.project-wiki-content');
        if (!container) {
            return false;
        }

        var el = document.getElementById(id);
        if (!el || !container.contains(el)) {
            var lower = id.toLowerCase();
            var candidates = container.querySelectorAll('[id]');
            for (var i = 0; i < candidates.length; i++) {
                if ((candidates[i].id || '').toLowerCase() === lower) {
                    el = candidates[i];
                    break;
                }
            }
        }

        if (!el) {
            return false;
        }

        el.scrollIntoView({ behavior: 'smooth', block: 'start' });
        return true;
    },

    // ── Task-as-Folder File-Explorer 3-Zone Drag-and-Drop ──
    // Delegates drag events inside the Subtasks & Folder explorer container.
    // Never mutates the Blazor-owned DOM on drop; invokes OnFolderTaskMoved(taskId, targetParentId, beforeTaskId).
    initTaskFolderDragDrop: function (containerEl, dotNetRef) {
        if (!containerEl || !dotNetRef) {
            return;
        }

        if (containerEl._kfFolderDndAbort) {
            containerEl._kfFolderDndAbort.abort();
            containerEl._kfFolderDndAbort = null;
        }

        var controller = new AbortController();
        var signal = controller.signal;
        containerEl._kfFolderDndAbort = controller;

        var dragState = {
            draggedId: 0,
            targetParentId: -1,
            beforeTaskId: 0,
            mode: null
        };

        var clearIndicators = function () {
            containerEl.querySelectorAll('.drop-before, .drop-after, .drop-inside, .drop-root-target, .is-drag-source')
                .forEach(function (el) {
                    el.classList.remove('drop-before', 'drop-after', 'drop-inside', 'drop-root-target', 'is-drag-source');
                });
        };

        var clearDropTargetsOnly = function () {
            containerEl.querySelectorAll('.drop-before, .drop-after, .drop-inside, .drop-root-target')
                .forEach(function (el) {
                    el.classList.remove('drop-before', 'drop-after', 'drop-inside', 'drop-root-target');
                });
        };

        var nextSiblingNodeId = function (nodeEl) {
            var sib = nodeEl ? nodeEl.nextElementSibling : null;
            while (sib) {
                var id = Number(sib.dataset && sib.dataset.folderNodeId);
                if (Number.isInteger(id) && id > 0) {
                    return id;
                }
                sib = sib.nextElementSibling;
            }
            return 0;
        };

        containerEl.addEventListener('dragstart', function (e) {
            var interactive = e.target && e.target.closest
                ? e.target.closest('input, textarea, select, a, label, .task-explorer-row-actions button')
                : null;
            if (interactive) {
                e.preventDefault();
                return;
            }

            var row = e.target && e.target.closest ? e.target.closest('[data-folder-task-id]') : null;
            if (!row || !containerEl.contains(row)) {
                return;
            }

            var draggedId = Number(row.dataset.folderTaskId);
            if (!Number.isInteger(draggedId) || draggedId <= 0) {
                return;
            }

            dragState.draggedId = draggedId;
            dragState.targetParentId = -1;
            dragState.beforeTaskId = 0;
            dragState.mode = null;

            if (e.dataTransfer) {
                e.dataTransfer.effectAllowed = 'move';
                e.dataTransfer.setData('text/plain', String(draggedId));
            }

            var node = row.closest('[data-folder-node-id]');
            if (node) {
                node.classList.add('is-drag-source');
            }
        }, { signal: signal });

        containerEl.addEventListener('dragover', function (e) {
            if (!dragState.draggedId) {
                return;
            }

            var rootHeader = e.target && e.target.closest ? e.target.closest('[data-folder-root-id]') : null;
            if (rootHeader && containerEl.contains(rootHeader)) {
                var rootId = Number(rootHeader.dataset.folderRootId);
                if (Number.isInteger(rootId) && rootId >= 0) {
                    e.preventDefault();
                    if (e.dataTransfer) e.dataTransfer.dropEffect = 'move';
                    clearDropTargetsOnly();
                    rootHeader.classList.add('drop-root-target');
                    dragState.targetParentId = rootId;
                    dragState.beforeTaskId = 0;
                    dragState.mode = 'root';
                    return;
                }
            }

            var row = e.target && e.target.closest ? e.target.closest('[data-folder-task-id]') : null;
            if (!row || !containerEl.contains(row)) {
                return;
            }

            var targetId = Number(row.dataset.folderTaskId);
            var targetParentId = Number(row.dataset.folderParentId);
            if (!Number.isInteger(targetId) || targetId <= 0 || !Number.isInteger(targetParentId) || targetParentId < 0 || targetId === dragState.draggedId) {
                clearDropTargetsOnly();
                dragState.targetParentId = -1;
                dragState.mode = null;
                if (e.dataTransfer) e.dataTransfer.dropEffect = 'none';
                return;
            }

            // Reject dropping an ancestor onto one of its own descendants
            var draggedNode = containerEl.querySelector('[data-folder-node-id="' + dragState.draggedId + '"]');
            if (draggedNode && draggedNode.contains(row)) {
                clearDropTargetsOnly();
                dragState.targetParentId = -1;
                dragState.mode = null;
                if (e.dataTransfer) e.dataTransfer.dropEffect = 'none';
                return;
            }

            e.preventDefault();
            if (e.dataTransfer) e.dataTransfer.dropEffect = 'move';

            var rect = row.getBoundingClientRect();
            var yRatio = rect.height > 0 ? (e.clientY - rect.top) / rect.height : 0.5;
            clearDropTargetsOnly();

            if (yRatio < 0.25) {
                row.classList.add('drop-before');
                dragState.targetParentId = targetParentId;
                dragState.beforeTaskId = targetId;
                dragState.mode = 'before';
            } else if (yRatio > 0.75) {
                row.classList.add('drop-after');
                var rowNode = row.closest('[data-folder-node-id]');
                dragState.targetParentId = targetParentId;
                dragState.beforeTaskId = nextSiblingNodeId(rowNode);
                dragState.mode = 'after';
            } else {
                row.classList.add('drop-inside');
                dragState.targetParentId = targetId;
                dragState.beforeTaskId = 0;
                dragState.mode = 'inside';
            }
        }, { signal: signal });

        containerEl.addEventListener('dragleave', function (e) {
            if (e.relatedTarget && containerEl.contains(e.relatedTarget)) {
                return;
            }
            clearDropTargetsOnly();
        }, { signal: signal });

        containerEl.addEventListener('drop', function (e) {
            if (!dragState.draggedId || !dragState.mode || dragState.targetParentId < 0) {
                clearIndicators();
                dragState.draggedId = 0;
                dragState.targetParentId = -1;
                return;
            }

            e.preventDefault();
            var taskId = dragState.draggedId;
            var targetParentId = dragState.targetParentId;
            var beforeTaskId = dragState.beforeTaskId;

            clearIndicators();
            dragState.draggedId = 0;
            dragState.targetParentId = -1;
            dragState.beforeTaskId = 0;
            dragState.mode = null;

            if (taskId > 0 && targetParentId >= 0 && (targetParentId === 0 || taskId !== targetParentId)) {
                dotNetRef.invokeMethodAsync('OnFolderTaskMoved', taskId, targetParentId, beforeTaskId)
                    .catch(function () { /* circuit disconnected */ });
            }
        }, { signal: signal });

        containerEl.addEventListener('dragend', function () {
            clearIndicators();
            dragState.draggedId = 0;
            dragState.targetParentId = -1;
            dragState.beforeTaskId = 0;
            dragState.mode = null;
        }, { signal: signal });
    },

    destroyTaskFolderDragDrop: function (containerEl) {
        if (!containerEl) return;
        if (containerEl._kfFolderDndAbort) {
            containerEl._kfFolderDndAbort.abort();
            containerEl._kfFolderDndAbort = null;
        }
        containerEl.querySelectorAll('.drop-before, .drop-after, .drop-inside, .drop-root-target, .is-drag-source')
            .forEach(function (el) {
                el.classList.remove('drop-before', 'drop-after', 'drop-inside', 'drop-root-target', 'is-drag-source');
            });
    },

    scrollTaskFolderCurrentIntoView: function (containerEl) {
        if (!containerEl) return;
        var current = containerEl.querySelector('[data-testid="task-folder-current"]');
        if (!current) return;
        var header = containerEl.querySelector('[data-testid="task-folder-phase"]');
        var headerH = header ? Math.ceil(header.getBoundingClientRect().height) : 0;
        var cRect = containerEl.getBoundingClientRect();
        var rRect = current.getBoundingClientRect();
        if (rRect.top >= cRect.top + headerH + 6 && rRect.bottom <= cRect.bottom - 12) {
            return;
        }
        containerEl.scrollTop = Math.max(0, containerEl.scrollTop + (rRect.top - cRect.top) - headerH - 10);
    },

    // ── TaskDetailPanel Stretchable Width & Description Box Height ──
    initTaskDetailResize: function (panelEl) {
        if (!panelEl) return;

        var self = this;
        var applySavedPanelWidth = function () {
            try {
                var rawW = window.localStorage.getItem(self._taskPanelWidthStorageKey);
                if (rawW) {
                    var w = Number(rawW);
                    var maxW = Math.max(400, Math.floor(window.innerWidth * 0.96));
                    if (Number.isFinite(w) && w >= 360) {
                        panelEl.style.setProperty('--kf-task-panel-width', Math.min(w, maxW) + 'px');
                    }
                }
            } catch (_) { }
        };

        var applySavedDescHeight = function () {
            var descSection = panelEl.querySelector('[data-testid="task-detail-description-section"]');
            if (!descSection) return;
            try {
                var rawH = window.localStorage.getItem(self._taskDescHeightStorageKey);
                if (rawH) {
                    var h = Number(rawH);
                    var maxH = Math.max(120, Math.floor(window.innerHeight * 0.78));
                    if (Number.isFinite(h) && h >= 80) {
                        descSection.classList.add('has-custom-height');
                        descSection.style.setProperty('--kf-task-desc-height', Math.min(h, maxH) + 'px');
                    }
                }
            } catch (_) { }
        };

        applySavedPanelWidth();
        applySavedDescHeight();

        if (panelEl._kfPanelResizeAbort) {
            return;
        }

        var controller = new AbortController();
        var signal = controller.signal;
        panelEl._kfPanelResizeAbort = controller;

        var activeMode = null; // 'width' | 'desc'
        var activeHandle = null;
        var startY = 0;
        var startDescHeight = 0;

        panelEl.addEventListener('pointerdown', function (e) {
            if (e.button !== 0) return;

            var widthEdge = e.target && e.target.closest ? e.target.closest('[data-testid="task-detail-resize-handle"]') : null;
            if (widthEdge && panelEl.contains(widthEdge) && panelEl.getAttribute('data-size') !== 'full') {
                e.preventDefault();
                e.stopPropagation();
                activeMode = 'width';
                activeHandle = widthEdge;
                panelEl.classList.add('is-resizing');
                document.body.classList.add('kf-resizing-ew');
                try { if (widthEdge.setPointerCapture) widthEdge.setPointerCapture(e.pointerId); } catch (_) { }
                return;
            }

            var descHandle = e.target && e.target.closest ? e.target.closest('[data-testid="task-detail-description-resize-handle"]') : null;
            if (descHandle && panelEl.contains(descHandle)) {
                e.preventDefault();
                e.stopPropagation();
                var descSection = panelEl.querySelector('[data-testid="task-detail-description-section"]');
                var box = descSection ? descSection.querySelector('.markdown-editable-read, textarea.form-control') : null;
                activeMode = 'desc';
                activeHandle = descHandle;
                startY = e.clientY;
                startDescHeight = box ? Math.round(box.getBoundingClientRect().height) : 160;
                panelEl.classList.add('is-resizing');
                document.body.classList.add('kf-resizing-ns');
                try { if (descHandle.setPointerCapture) descHandle.setPointerCapture(e.pointerId); } catch (_) { }
            }
        }, { signal: signal });

        window.addEventListener('pointermove', function (e) {
            if (!activeMode) return;

            if (activeMode === 'width') {
                var minW = 360;
                var maxW = Math.max(minW, Math.floor(window.innerWidth * 0.96));
                var nextW = Math.round(Math.max(minW, Math.min(maxW, window.innerWidth - e.clientX)));
                panelEl.style.setProperty('--kf-task-panel-width', nextW + 'px');
                panelEl._kfPendingPanelWidth = nextW;
            } else if (activeMode === 'desc') {
                var descSection = panelEl.querySelector('[data-testid="task-detail-description-section"]');
                if (!descSection) return;
                var minH = 80;
                var maxH = Math.max(minH, Math.floor(window.innerHeight * 0.78));
                var nextH = Math.round(Math.max(minH, Math.min(maxH, startDescHeight + (e.clientY - startY))));
                descSection.classList.remove('is-expanded');
                descSection.classList.add('has-custom-height');
                descSection.style.setProperty('--kf-task-desc-height', nextH + 'px');
                panelEl._kfPendingDescHeight = nextH;
            }
        }, { signal: signal });

        var finishDrag = function (e) {
            if (!activeMode) return;
            var mode = activeMode;
            if (activeHandle && e && typeof e.pointerId === 'number') {
                try {
                    if (activeHandle.hasPointerCapture && activeHandle.hasPointerCapture(e.pointerId)) {
                        activeHandle.releasePointerCapture(e.pointerId);
                    }
                } catch (_) { }
            }
            activeMode = null;
            activeHandle = null;
            panelEl.classList.remove('is-resizing');
            document.body.classList.remove('kf-resizing-ew', 'kf-resizing-ns');

            try {
                if (mode === 'width' && panelEl._kfPendingPanelWidth) {
                    window.localStorage.setItem(self._taskPanelWidthStorageKey, String(panelEl._kfPendingPanelWidth));
                    panelEl._kfPendingPanelWidth = null;
                } else if (mode === 'desc' && panelEl._kfPendingDescHeight) {
                    window.localStorage.setItem(self._taskDescHeightStorageKey, String(panelEl._kfPendingDescHeight));
                    panelEl._kfPendingDescHeight = null;
                }
            } catch (_) { }
        };

        window.addEventListener('pointerup', finishDrag, { signal: signal });
        window.addEventListener('pointercancel', finishDrag, { signal: signal });

        panelEl.addEventListener('dblclick', function (e) {
            var widthEdge = e.target && e.target.closest ? e.target.closest('[data-testid="task-detail-resize-handle"]') : null;
            if (widthEdge && panelEl.contains(widthEdge)) {
                e.preventDefault();
                e.stopPropagation();
                panelEl.style.removeProperty('--kf-task-panel-width');
                try { window.localStorage.removeItem(self._taskPanelWidthStorageKey); } catch (_) { }
                return;
            }

            var descHandle = e.target && e.target.closest ? e.target.closest('[data-testid="task-detail-description-resize-handle"]') : null;
            if (descHandle && panelEl.contains(descHandle)) {
                e.preventDefault();
                e.stopPropagation();
                var descSection = panelEl.querySelector('[data-testid="task-detail-description-section"]');
                if (descSection) {
                    descSection.classList.remove('has-custom-height');
                    descSection.style.removeProperty('--kf-task-desc-height');
                }
                try { window.localStorage.removeItem(self._taskDescHeightStorageKey); } catch (_) { }
            }
        }, { signal: signal });
    },

    destroyTaskDetailResize: function (panelEl) {
        if (!panelEl) return;
        if (panelEl._kfPanelResizeAbort) {
            panelEl._kfPanelResizeAbort.abort();
            panelEl._kfPanelResizeAbort = null;
        }
        panelEl.classList.remove('is-resizing');
        document.body.classList.remove('kf-resizing-ew', 'kf-resizing-ns');
    },

    registerSystemMapBridge: function (dotNetRef, allowedOrigin) {
        this.unregisterSystemMapBridge();
        if (!dotNetRef) return;

        let expectedOrigin = null;
        if (allowedOrigin) {
            try {
                expectedOrigin = new URL(allowedOrigin, window.location.href).origin;
            } catch (_) {
                expectedOrigin = null;
            }
        }

        const handler = function (event) {
            if (!event || !event.data || typeof event.data !== 'object') return;
            if (expectedOrigin && event.origin && event.origin !== expectedOrigin) return;

            const payload = event.data;
            if (payload.type === 'systemmap:open-ticket') {
                const parsedId = Number(payload.taskId);
                if (Number.isInteger(parsedId) && parsedId > 0) {
                    dotNetRef.invokeMethodAsync('OnSystemMapOpenTicket', parsedId).catch(() => { });
                }
            } else if (payload.type === 'systemmap:node-selected') {
                const viewSlug = typeof payload.viewSlug === 'string' ? payload.viewSlug : null;
                const nodeId = typeof payload.nodeId === 'string' ? payload.nodeId : null;
                dotNetRef.invokeMethodAsync('OnSystemMapNodeSelected', viewSlug, nodeId).catch(() => { });
            }
        };

        window.addEventListener('message', handler);
        window._kfSysMapBridge = { handler: handler, dotNetRef: dotNetRef };
    },

    placeBoardCardMenu: function (taskId) {
        var menu = document.querySelector('[data-testid="board-card-menu-overlay"]');
        var toggle = menu && menu.querySelector('[data-testid="board-card-' + taskId + '-remove-queue"]')
            ? document.querySelector('[data-testid="board-card-' + taskId + '-queue-fleet-btn"]')
            : document.querySelector('[data-testid="board-card-' + taskId + '-menu"]');
        if (!toggle || !menu) return;
        var rect = toggle.getBoundingClientRect();
        menu.style.position = 'fixed';
        menu.style.zIndex = '2000';
        menu.style.display = 'block';
        var width = menu.offsetWidth || 160;
        var left = Math.min(window.innerWidth - width - 8, Math.max(8, rect.right - width));
        var top = rect.bottom + 4;
        if (top + menu.offsetHeight > window.innerHeight - 8)
            top = Math.max(8, rect.top - menu.offsetHeight - 4);
        menu.style.left = left + 'px';
        menu.style.top = top + 'px';
    },

    bindBoardCardMenuDismiss: function (dotNetRef) {
        if (window._kfBoardCardMenuDismiss) return;
        var onKey = function (event) {
            if (event.key === 'Escape')
                dotNetRef.invokeMethodAsync('CloseBoardCardMenu').catch(function () { });
        };
        var onPointer = function (event) {
            var menu = document.querySelector('[data-testid="board-card-menu-overlay"]');
            if (!menu) return;
            if (menu.contains(event.target)) return;
            if (event.target.closest && (event.target.closest('.board-card-menu-toggle') || event.target.closest('.board-card-queue-btn'))) return;
            dotNetRef.invokeMethodAsync('CloseBoardCardMenu').catch(function () { });
        };
        document.addEventListener('keydown', onKey);
        document.addEventListener('mousedown', onPointer);
        window._kfBoardCardMenuDismiss = { onKey: onKey, onPointer: onPointer };
    },

    unbindBoardCardMenuDismiss: function () {
        var bound = window._kfBoardCardMenuDismiss;
        if (!bound) return;
        document.removeEventListener('keydown', bound.onKey);
        document.removeEventListener('mousedown', bound.onPointer);
        window._kfBoardCardMenuDismiss = null;
    },

    unregisterSystemMapBridge: function () {
        const existing = window._kfSysMapBridge;
        if (!existing) return;
        if (existing.handler) {
            window.removeEventListener('message', existing.handler);
        }
        window._kfSysMapBridge = null;
    }
};
