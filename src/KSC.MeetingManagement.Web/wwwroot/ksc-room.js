// Browser side of the meeting room: device preview and the LiveKit connection. The library is bundled (lib/livekit-client),
// nothing is loaded from the internet. This file only talks to the DOM and reports state back to the Blazor page.
import { AudioPresets, Room, RoomEvent, ScreenSharePresets, Track, ConnectionState, VideoPresets } from "./lib/livekit-client/livekit-client.esm.mjs";

let previewStream = null;
let room = null;
let dotnet = null;
let tiles = null;
let expandedTile = null;
let whiteboardCanvas = null;
let presenterIdentity = "";
let localIsPresenter = false;
let localCanManageRoom = false;
let roomManagerIdentities = new Set();
let whiteboardState = [];
let whiteboardRedoState = [];
let whiteboardActive = false;
let whiteboardTool = "pen";
let whiteboardStrokeWidth = 5;
let whiteboardFillColor = "#dbeafe";
let whiteboardFillEnabled = false;
let whiteboardDraft = null;
let whiteboardDrag = null;
let whiteboardSelection = new Set();
let whiteboardMarquee = null;
let whiteboardSelectionClick = false;
let whiteboardPendingDelete = null;
let whiteboardKeyHandler = null;
let recordingActive = false;
let localRecorder = null;
let sharedRoomFile = null;
let muteAllAnnounced = false;
let whiteboardEditors = new Set();
let fileShareIdentities = new Set();
let videoQualityMode = "auto";
let currentConnectionQuality = "unknown";
const whiteboardTopic = "ksc-whiteboard-v1";
const screenShareTopic = "ksc-screen-share-v1";
const pendingPermissionRequestTimers = new Map();
const roomWindowCleanupGroups = [];
const roomWindowDefaults = {
    participants: {
        x: () => window.matchMedia("(max-width: 760px)").matches ? 8 : window.innerWidth - 380,
        y: () => window.matchMedia("(max-width: 760px)").matches ? 64 : 80,
        width: () => window.matchMedia("(max-width: 760px)").matches ? Math.min(window.innerWidth - 16, 380) : 360,
        height: () => window.matchMedia("(max-width: 760px)").matches ? Math.min(window.innerHeight * .7, 560) : 320
    },
    chat: { x: () => window.innerWidth - 750, y: () => 90, width: 350, height: 500 },
    "shared-file": { x: () => window.innerWidth * .08, y: () => window.innerHeight * .09, width: () => window.innerWidth * .84, height: () => window.innerHeight * .76 },
    whiteboard: {
        x: () => window.matchMedia("(max-width: 760px)").matches ? 8 : window.innerWidth * .1,
        y: () => window.matchMedia("(max-width: 760px)").matches ? Math.max(56, window.innerHeight * .08) : window.innerHeight * .1,
        width: () => window.matchMedia("(max-width: 760px)").matches ? Math.min(window.innerWidth - 16, window.innerWidth * .94) : window.innerWidth * .8,
        height: () => window.matchMedia("(max-width: 760px)").matches ? Math.min(window.innerHeight * .66, 560) : window.innerHeight * .76
    },
    transcript: { x: () => window.innerWidth - 440, y: () => 110, width: 420, height: 360 }
};
let roomWindowContainer = null;
let roomWindowStorageKey = "";
let roomWindowZ = 120;
const roomWindowElements = new Map();

export function isSupported() {
    return !!(navigator.mediaDevices && navigator.mediaDevices.getUserMedia && window.RTCPeerConnection);
}

/** User-managed room windows: drag, resize, minimize, maximize, close and restore. */
export function initializeRoomWindows(container, storageKey) {
    disposeRoomWindows();
    if (!(container instanceof HTMLElement)) return;
    roomWindowContainer = container;
    roomWindowStorageKey = storageKey;
    const initialize = (root, bringNewWindowsToFront = false) => {
        const currentState = readRoomWindows();
        const register = element => {
            const isNewWindow = registerRoomWindow(element, currentState);
            if (bringNewWindowsToFront && isNewWindow && !element.classList.contains("ksc-window-hidden") && !element.classList.contains("ksc-whiteboard-collapsed")) {
                activateRoomWindow(element);
            }
        };
        if (root instanceof HTMLElement && root.matches("[data-room-window]")) register(root);
        root.querySelectorAll?.("[data-room-window]").forEach(register);
    };
    initialize(container);
    const observer = new MutationObserver(records => {
        for (const record of records) {
            for (const node of record.addedNodes) initialize(node, true);
            for (const node of record.removedNodes) {
                if (!(node instanceof HTMLElement)) continue;
                const removed = node.matches("[data-room-window]") ? [node] : [];
                removed.push(...node.querySelectorAll("[data-room-window]"));
                for (const element of removed) {
                    if (element.isConnected) continue;
                    const entry = roomWindowElements.get(element.dataset.roomWindow);
                    if (!entry || entry.element !== element) continue;
                    entry.dispose();
                    roomWindowElements.delete(element.dataset.roomWindow);
                }
            }
        }
    });
    observer.observe(container, { childList: true, subtree: true });
    roomWindowCleanupGroups.push(() => observer.disconnect());
    const resize = () => {
        const isMobile = window.matchMedia("(max-width: 760px)").matches;
        roomWindowContainer?.querySelectorAll("[data-room-window]").forEach(element => {
            if (element.classList.contains("is-maximized")) return;
            const rect = element.getBoundingClientRect();
            if (isMobile) {
                const width = Math.min(rect.width, window.innerWidth * .94);
                const height = Math.min(rect.height, window.innerHeight * .68);
                element.style.width = `${width}px`;
                element.style.height = `${height}px`;
                element.style.maxHeight = "68dvh";
                element.style.left = `${Math.max(8, Math.min(rect.left, window.innerWidth - width - 8))}px`;
                element.style.top = `${Math.max(56, Math.min(rect.top, window.innerHeight - height - 8))}px`;
            } else {
                element.style.maxHeight = "calc(100dvh - 1rem)";
                element.style.left = `${Math.max(0, Math.min(rect.left, window.innerWidth - Math.min(rect.width, 180)))}px`;
                element.style.top = `${Math.max(48, Math.min(rect.top, window.innerHeight - 72))}px`;
            }
        });
        saveRoomWindows();
    };
    window.addEventListener("resize", resize);
    roomWindowCleanupGroups.push(() => window.removeEventListener("resize", resize));
    const updateDockPosition = () => {
        const toolbar = roomWindowContainer?.querySelector(".ksc-room-bar");
        const dock = roomWindowContainer?.querySelector(".ksc-room-window-dock");
        if (!toolbar || !dock) return;
        // Keep the touch dock in its CSS safe-area slot; the desktop layout
        // positions it directly above an expanded control panel.
        if (window.matchMedia("(max-width: 760px)").matches) {
            const roomPage = toolbar.closest(".ksc-room-page");
            if (roomPage) {
                const clearance = toolbar.classList.contains("ksc-room-bar-open")
                    ? Math.max(0, window.innerHeight - toolbar.getBoundingClientRect().top) + 12
                    : 0;
                roomPage.style.setProperty("--ksc-mobile-controls-clearance", `${clearance}px`);
            }
            for (const property of ["inset", "left", "top", "right", "transform"]) dock.style.removeProperty(property);
            if (toolbar.classList.contains("ksc-room-bar-open")) {
                const toolbarRect = toolbar.getBoundingClientRect();
                const dockHeight = dock.getBoundingClientRect().height || 46;
                dock.style.bottom = `${Math.max(8, window.innerHeight - toolbarRect.top + 8)}px`;
                dock.style.left = `${(window.innerWidth - dock.getBoundingClientRect().width) / 2}px`;
                dock.style.transform = "none";
            } else {
                dock.style.removeProperty("bottom");
            }
            return;
        }
        const toolbarRect = toolbar.getBoundingClientRect();
        const dockRect = dock.getBoundingClientRect();
        if (!Number.isFinite(toolbarRect.top) || toolbarRect.height === 0) return;
        const gap = 10;
        const dockWidth = dockRect.width || 46;
        const dockHeight = dockRect.height || 46;
        let left = toolbarRect.left - dockWidth - gap;
        if (left < 8) left = toolbarRect.right + gap;
        left = Math.max(8, Math.min(left, window.innerWidth - dockWidth - 8));
        const top = Math.max(8, Math.min(toolbarRect.top + (toolbarRect.height - dockHeight) / 2, window.innerHeight - dockHeight - 8));
        dock.style.inset = "auto";
        dock.style.left = `${left}px`;
        dock.style.top = `${top}px`;
        dock.style.right = "auto";
        dock.style.bottom = "auto";
        dock.style.transform = "none";
    };
    const toolbar = container.querySelector(".ksc-room-bar");
    if (toolbar) {
        const toolbarObserver = new ResizeObserver(updateDockPosition);
        toolbarObserver.observe(toolbar);
        roomWindowCleanupGroups.push(() => toolbarObserver.disconnect());
    }
    window.addEventListener("resize", updateDockPosition);
    roomWindowCleanupGroups.push(() => window.removeEventListener("resize", updateDockPosition));
    updateDockPosition();
}

function registerRoomWindow(element, saved) {
    const name = element.dataset.roomWindow;
    const old = roomWindowElements.get(name);
    if (old?.element === element) return false;
    old?.dispose();
    const disposeWindow = initializeRoomWindow(element, saved);
    const dispose = () => {
        disposeWindow();
    };
    roomWindowElements.set(name, { element, dispose });
    return true;
}

function readRoomWindows() {
    try { return JSON.parse(localStorage.getItem(roomWindowStorageKey) || "{}"); } catch { return {}; }
}

function saveRoomWindows() {
    if (!roomWindowStorageKey || !roomWindowContainer) return;
    const state = readRoomWindows();
    roomWindowContainer.querySelectorAll("[data-room-window]").forEach(element => {
        const name = element.dataset.roomWindow;
        // Blazor conditionally removes closed windows; don't let a stale save
        // reintroduce state for an element that is being removed.
        if (!element.isConnected) return;
        const rect = element.getBoundingClientRect();
        if (element.classList.contains("ksc-window-hidden") || rect.width === 0) {
            state[name] = { ...(state[name] || {}), minimized: false, maximized: false, restoreRect: null };
            return;
        }
        const old = state[name] || {};
        const minimized = element.classList.contains("is-minimized");
        const maximized = element.classList.contains("is-maximized");
        const preserveGeometry = minimized || maximized;
        state[name] = {
            ...old,
            ...(!preserveGeometry && rect.width > 0 ? { left: `${Math.round(rect.left)}px`, top: `${Math.round(rect.top)}px`, width: `${Math.round(rect.width)}px`, height: `${Math.round(rect.height)}px` } : {}),
            z: Number(element.style.zIndex) || 120,
            minimized,
            maximized,
            restoreRect: element.dataset.restoreRect || old.restoreRect || null
        };
    });
    try { localStorage.setItem(roomWindowStorageKey, JSON.stringify(state)); } catch { /* local storage may be disabled */ }
}

function activateRoomWindow(element) {
    if (!element?.isConnected) return;
    roomWindowElements.forEach(entry => entry.element.classList.toggle("is-active", entry.element === element));
    element.style.zIndex = String(++roomWindowZ);
    saveRoomWindows();
}

function updateRoomWindowMaximizeButton(element) {
    const button = element.querySelector('[data-room-window-action="maximize"]');
    if (!button) return;
    const maximized = element.classList.contains("is-maximized");
    button.textContent = maximized ? "❐" : "□";
    button.setAttribute("aria-label", maximized ? "بازگردانی اندازهٔ پنجره" : "بزرگ‌نمایی پنجره");
    button.title = maximized ? "بازگردانی اندازه" : "بزرگ‌نمایی";
}

function initializeRoomWindow(element, saved) {
    const name = element.dataset.roomWindow;
    const defaults = roomWindowDefaults[name];
    if (!defaults) return () => {};
    const cleanups = [];
    element.dataset.roomWindowReady = "true";
    element.classList.add("ksc-room-window");
    const state = saved[name] || {};
    const startsCollapsed = element.classList.contains("ksc-whiteboard-collapsed");
    const rect = element.getBoundingClientRect();
    const resolve = value => typeof value === "function" ? value() : value;
    const defaultWidth = resolve(defaults.width);
    const defaultHeight = resolve(defaults.height);
    const savedLeft = Number.parseFloat(state.left);
    const savedTop = Number.parseFloat(state.top);
    const savedWidth = Number.parseFloat(state.width);
    const savedHeight = Number.parseFloat(state.height);
    // Older saved layouts could leave the roster pinned to the bottom-left,
    // covering the meeting stage. Give that specific stale placement a fresh,
    // unobtrusive default while keeping intentional positions elsewhere.
    const resetRosterPlacement = name === "participants"
        && ((Number.isFinite(savedLeft) && savedLeft < window.innerWidth * .25)
            || (Number.isFinite(savedTop) && savedTop > window.innerHeight * .42));
    const isMobile = window.matchMedia("(max-width: 760px)").matches;
    // The previous participant roster was a bottom-anchored panel. Its saved
    // coordinates are viewport-relative and can land over the controls after
    // the panel became a draggable window, especially on phones.
    const resetMobileRosterPlacement = name === "participants" && isMobile;
    const maxWindowWidth = Math.max(180, window.innerWidth - 16);
    const maxWindowHeight = Math.max(120, window.innerHeight - 16);
    const widthLimit = isMobile ? Math.min(maxWindowWidth, window.innerWidth * .94) : maxWindowWidth;
    const heightLimit = isMobile ? Math.min(maxWindowHeight, window.innerHeight * .68) : maxWindowHeight;
    const resetPlacement = resetRosterPlacement || resetMobileRosterPlacement;
    const width = Math.min(!resetPlacement && Number.isFinite(savedWidth) ? savedWidth : defaultWidth, widthLimit);
    const height = Math.min(!resetPlacement && Number.isFinite(savedHeight) ? savedHeight : defaultHeight, heightLimit);
    element.style.position = "fixed";
    element.style.boxSizing = "border-box";
    const left = resetPlacement ? resolve(defaults.x) : Number.isFinite(savedLeft) ? savedLeft : resolve(defaults.x);
    const top = resetPlacement ? resolve(defaults.y) : Number.isFinite(savedTop) ? savedTop : resolve(defaults.y);
    element.style.left = `${Math.max(8, Math.min(left, window.innerWidth - width - 8))}px`;
    element.style.top = `${Math.max(56, Math.min(top, window.innerHeight - 100))}px`;
    element.style.right = "auto";
    element.style.bottom = "auto";
    element.style.width = `${width}px`;
    element.style.height = `${height}px`;
    element.style.maxWidth = "calc(100vw - 1rem)";
    element.style.maxHeight = isMobile ? "68dvh" : "calc(100dvh - 1rem)";
    if (!resetPlacement && state.restoreRect) element.dataset.restoreRect = state.restoreRect;
    if (resetPlacement) {
        state[name] = {
            ...(state[name] || {}),
            left: element.style.left,
            top: element.style.top,
            width: element.style.width,
            height: element.style.height,
            restoreRect: null,
            minimized: false,
            maximized: false
        };
        try { localStorage.setItem(roomWindowStorageKey, JSON.stringify(state)); } catch { /* local storage may be disabled */ }
    }
    element.style.zIndex = String(state.z || ++roomWindowZ);
    roomWindowZ = Math.max(roomWindowZ, Number(element.style.zIndex) || 120);
    if (!startsCollapsed && state.minimized && !element.classList.contains("ksc-window-hidden")) element.classList.add("is-minimized");
    if (!startsCollapsed && state.maximized) element.classList.add("is-maximized");
    updateRoomWindowMaximizeButton(element);

    const onPointerDown = () => activateRoomWindow(element);
    element.addEventListener("pointerdown", onPointerDown);
    cleanups.push(() => element.removeEventListener("pointerdown", onPointerDown));
    const resizeObserver = new ResizeObserver(() => {
        if (!element.classList.contains("is-minimized")) saveRoomWindows();
    });
    resizeObserver.observe(element);
    cleanups.push(() => resizeObserver.disconnect());

    const titlebar = element.querySelector("[data-room-drag-handle]");
    if (titlebar) {
        const onWindowAction = event => {
            const button = event.target.closest("[data-room-window-action]");
            if (!button || !titlebar.contains(button)) return;
            event.preventDefault();
            event.stopPropagation();
            const action = button.dataset.roomWindowAction;
            if (action === "close") void dotnet?.invokeMethodAsync("OnRoomWindowCloseRequested", name);
            else setRoomWindowState(name, action);
        };
        titlebar.addEventListener("click", onWindowAction);
        cleanups.push(() => titlebar.removeEventListener("click", onWindowAction));
        const down = event => {
            if (event.button !== 0 || event.target.closest("button,a,input,textarea,select,[data-room-no-drag]")) return;
            if (element.classList.contains("is-maximized")) return;
            activateRoomWindow(element);
            const rect = element.getBoundingClientRect();
            const offsetX = event.clientX - rect.left;
            const offsetY = event.clientY - rect.top;
            titlebar.setPointerCapture?.(event.pointerId);
            const move = moveEvent => {
                element.style.left = `${Math.max(0, Math.min(window.innerWidth - 100, moveEvent.clientX - offsetX))}px`;
                element.style.top = `${Math.max(0, Math.min(window.innerHeight - 56, moveEvent.clientY - offsetY))}px`;
            };
            const up = () => {
                titlebar.removeEventListener("pointermove", move);
                titlebar.removeEventListener("pointerup", up);
                titlebar.removeEventListener("pointercancel", up);
                saveRoomWindows();
            };
            titlebar.addEventListener("pointermove", move);
            titlebar.addEventListener("pointerup", up, { once: true });
            titlebar.addEventListener("pointercancel", up, { once: true });
            event.preventDefault();
        };
        titlebar.addEventListener("pointerdown", down);
        cleanups.push(() => titlebar.removeEventListener("pointerdown", down));
    }
    let resizeHandles = [...element.querySelectorAll(".ksc-room-window-resize-handle")];
    let generatedResizeHandles = false;
    if (resizeHandles.length === 0) {
        generatedResizeHandles = true;
        resizeHandles = ["left", "right"].map(side => {
            const handle = document.createElement("span");
            handle.className = `ksc-room-window-resize-handle ksc-room-window-resize-${side}`;
            handle.setAttribute("aria-hidden", "true");
            element.append(handle);
            return handle;
        });
    }
    const resizeCleanups = resizeHandles.map(handle => {
        const side = handle.classList.contains("ksc-room-window-resize-left") ? "left" : "right";
        const resizeStart = event => {
            if (event.button !== 0 || element.classList.contains("is-maximized") || element.classList.contains("is-minimized")) return;
            event.preventDefault();
            event.stopPropagation();
            activateRoomWindow(element);
            const rect = element.getBoundingClientRect();
            const startX = event.clientX;
            const startY = event.clientY;
            const startWidth = rect.width;
            handle.setPointerCapture?.(event.pointerId);
            const resizeMove = moveEvent => {
                const deltaX = moveEvent.clientX - startX;
                const availableWidth = side === "left" ? rect.right - 8 : window.innerWidth - rect.left - 8;
                const width = Math.max(Math.min(272, availableWidth), Math.min(availableWidth, startWidth + (side === "left" ? -deltaX : deltaX)));
                element.style.width = `${width}px`;
                if (side === "left") element.style.left = `${rect.right - width}px`;
            };
            const resizeEnd = () => {
                window.removeEventListener("pointermove", resizeMove);
                window.removeEventListener("pointerup", resizeEnd);
                window.removeEventListener("pointercancel", resizeEnd);
                saveRoomWindows();
            };
            window.addEventListener("pointermove", resizeMove);
            window.addEventListener("pointerup", resizeEnd, { once: true });
            window.addEventListener("pointercancel", resizeEnd, { once: true });
        };
        handle.addEventListener("pointerdown", resizeStart);
        return () => {
            handle.removeEventListener("pointerdown", resizeStart);
            if (generatedResizeHandles) handle.remove();
        };
    });
    cleanups.push(...resizeCleanups);
    const resizeCorner = element.querySelector(".ksc-room-window-resize-corner");
    if (resizeCorner) {
        const cornerResize = event => {
            if (event.button !== 0 || element.classList.contains("is-maximized") || element.classList.contains("is-minimized")) return;
            event.preventDefault();
            event.stopPropagation();
            activateRoomWindow(element);
            const rect = element.getBoundingClientRect();
            const startX = event.clientX;
            const startY = event.clientY;
            const startWidth = rect.width;
            const startHeight = rect.height;
            const resizeCornerOnLeft = event.clientX < rect.left + rect.width / 2;
            resizeCorner.setPointerCapture?.(event.pointerId);
            const resizeMove = moveEvent => {
                const resizeFromLeft = resizeCornerOnLeft;
                const maxWidth = resizeFromLeft ? rect.right - 8 : window.innerWidth - rect.left - 8;
                const maxHeight = window.innerHeight - rect.top - 8;
                const widthDelta = resizeFromLeft ? startX - moveEvent.clientX : moveEvent.clientX - startX;
                const width = Math.max(Math.min(272, maxWidth), Math.min(maxWidth, startWidth + widthDelta));
                element.style.width = `${width}px`;
                if (resizeFromLeft) element.style.left = `${rect.right - width}px`;
                element.style.height = `${Math.max(80, Math.min(maxHeight, startHeight + moveEvent.clientY - startY))}px`;
            };
            const resizeEnd = () => {
                window.removeEventListener("pointermove", resizeMove);
                window.removeEventListener("pointerup", resizeEnd);
                window.removeEventListener("pointercancel", resizeEnd);
                saveRoomWindows();
            };
            window.addEventListener("pointermove", resizeMove);
            window.addEventListener("pointerup", resizeEnd, { once: true });
            window.addEventListener("pointercancel", resizeEnd, { once: true });
        };
        resizeCorner.addEventListener("pointerdown", cornerResize);
        cleanups.push(() => resizeCorner.removeEventListener("pointerdown", cornerResize));
    }
    return () => {
        for (const cleanup of cleanups.reverse()) cleanup();
        delete element.dataset.roomWindowReady;
        delete element.dataset.restoreRect;
        element.classList.remove("is-minimized", "is-maximized");
        element.style.removeProperty("position");
        element.style.removeProperty("box-sizing");
        element.style.removeProperty("left");
        element.style.removeProperty("top");
        element.style.removeProperty("right");
        element.style.removeProperty("bottom");
        element.style.removeProperty("width");
        element.style.removeProperty("height");
        element.style.removeProperty("max-width");
        element.style.removeProperty("max-height");
        element.style.removeProperty("z-index");
    };
}

function containerWindowDockButton(name, restore) {
    // The room dock remains available as a reliable restore/open location.
}

export function setRoomWindowState(name, action) {
    const element = roomWindowElements.get(name)?.element;
    if (!element?.isConnected) return false;
    activateRoomWindow(element);
    if (action === "minimize") {
        if (element.classList.contains("is-minimized")) {
            element.classList.remove("is-minimized");
            const saved = readRoomWindows()[name];
            if (saved?.maximized && saved.restoreRect) element.dataset.restoreRect = saved.restoreRect;
            if (saved?.maximized) element.classList.add("is-maximized");
            else restoreRoomWindowGeometry(element);
        } else {
            if (element.classList.contains("is-maximized")) {
                element.classList.remove("is-maximized");
                restoreRoomWindowGeometry(element);
            }
            element.classList.add("is-minimized");
        }
    } else if (action === "maximize") {
        element.classList.remove("is-minimized");
        if (!element.classList.contains("is-maximized")) {
            const rect = element.getBoundingClientRect();
            const restore = readRoomWindows()[name];
            const numberOr = (value, fallback) => Number.isFinite(Number.parseFloat(value)) ? Number.parseFloat(value) : fallback;
            element.dataset.restoreRect = JSON.stringify({
                left: numberOr(element.style.left, numberOr(restore?.left, rect.left)),
                top: numberOr(element.style.top, numberOr(restore?.top, rect.top)),
                width: numberOr(element.style.width, numberOr(restore?.width, rect.width)),
                height: numberOr(element.style.height, numberOr(restore?.height, rect.height))
            });
            element.classList.add("is-maximized");
        } else {
            // Remove the maximized rules before restoring inline geometry; otherwise
            // the CSS insets/auto size keep winning and the resize handles stay disabled.
            element.classList.remove("is-maximized");
            restoreRoomWindowGeometry(element);
        }
    } else {
        return false;
    }
    updateRoomWindowMaximizeButton(element);
    saveRoomWindows();
    return true;
}

export function restoreRoomWindow(name) {
    const element = roomWindowElements.get(name)?.element;
    if (!element) return false;
    const saved = readRoomWindows()[name];
    let restore = null;
    try { restore = JSON.parse(element.dataset.restoreRect || saved?.restoreRect || "null"); } catch { /* use saved geometry below */ }
    element.hidden = false;
    element.dataset.roomWindowClosed = "false";
    element.classList.remove("ksc-window-hidden", "ksc-whiteboard-collapsed");
    element.classList.remove("is-minimized");
    element.classList.remove("is-maximized");
    if (saved) {
        const isMobile = window.matchMedia("(max-width: 760px)").matches;
        const widthLimit = Math.min(window.innerWidth - 16, isMobile ? window.innerWidth * .94 : window.innerWidth - 16);
        const heightLimit = Math.min(window.innerHeight - 16, isMobile ? window.innerHeight * .68 : window.innerHeight - 16);
        const width = Math.min(restore?.width || Number.parseFloat(saved.width) || element.getBoundingClientRect().width, widthLimit);
        const height = Math.min(restore?.height || Number.parseFloat(saved.height) || element.getBoundingClientRect().height, heightLimit);
        const left = restore?.left ?? Number.parseFloat(saved.left);
        const top = restore?.top ?? Number.parseFloat(saved.top);
        element.style.width = `${width}px`;
        element.style.height = `${height}px`;
        element.style.left = `${Math.max(8, Math.min(Number.isFinite(left) ? left : 8, window.innerWidth - width - 8))}px`;
        element.style.top = `${Math.max(56, Math.min(Number.isFinite(top) ? top : 56, window.innerHeight - 100))}px`;
    }
    delete element.dataset.restoreRect;
    if (saved?.maximized && saved.restoreRect) element.dataset.restoreRect = saved.restoreRect;
    updateRoomWindowMaximizeButton(element);
    activateRoomWindow(element);
    containerWindowDockButton(name, false);
    saveRoomWindows();
    return true;
}

function restoreRoomWindowGeometry(element) {
    try {
        const restore = JSON.parse(element.dataset.restoreRect || "{}");
        const isMobile = window.matchMedia("(max-width: 760px)").matches;
        const widthLimit = Math.min(window.innerWidth - 16, isMobile ? window.innerWidth * .94 : window.innerWidth - 16);
        const heightLimit = Math.min(window.innerHeight - 16, isMobile ? window.innerHeight * .68 : window.innerHeight - 16);
        const width = Math.min(Number.isFinite(restore.width) ? restore.width : element.getBoundingClientRect().width, widthLimit);
        const height = Math.min(Number.isFinite(restore.height) ? restore.height : element.getBoundingClientRect().height, heightLimit);
        const left = Math.max(8, Math.min(Number.isFinite(restore.left) ? restore.left : 8, window.innerWidth - width - 8));
        const top = Math.max(56, Math.min(Number.isFinite(restore.top) ? restore.top : 56, window.innerHeight - height - 8));
        element.style.left = `${left}px`;
        element.style.top = `${top}px`;
        element.style.width = `${width}px`;
        element.style.height = `${height}px`;
    } catch { /* retain current geometry when saved state is malformed */ }
    delete element.dataset.restoreRect;
}

function disposeRoomWindows() {
    for (const entry of roomWindowElements.values()) entry.dispose();
    roomWindowElements.clear();
    roomWindowCleanupGroups.splice(0).forEach(cleanup => cleanup());
    roomWindowContainer = null;
    roomWindowStorageKey = "";
}

/** Opens camera and microphone only to show a self view before joining. Returns an error code or "ok". */
export async function startPreview(videoElement, wantVideo, wantAudio) {
    await stopPreview();
    try {
        previewStream = await navigator.mediaDevices.getUserMedia({
            video: wantVideo ? { width: { ideal: 1920 }, height: { ideal: 1080 }, frameRate: { ideal: 30, max: 30 } } : false,
            audio: wantAudio
        });
        if (videoElement) {
            videoElement.srcObject = previewStream;
            videoElement.muted = true;
            await videoElement.play().catch(() => { });
        }
        return "ok";
    } catch (e) {
        return e && e.name ? e.name : "error"; // NotAllowedError, NotFoundError, NotReadableError, ...
    }
}

export async function stopPreview() {
    if (previewStream) {
        previewStream.getTracks().forEach(t => t.stop());
        previewStream = null;
    }
}

/** Connects with the token issued by the API. mic/camera tell whether to publish them right away. */
export async function connect(serverUrl, token, iceServers, container, boardCanvas, reference, mic, camera, organizerIdentity, isOrganizer = false, canManageRoom = isOrganizer, managerIdentities = [], initialWhiteboardEditors = [], initialScreenShareApproved = false, initialFileShareApproved = false, initialFileShareIdentities = []) {
    await disconnect();
    await stopPreview();
    dotnet = reference;
    tiles = container;
    whiteboardCanvas = typeof boardCanvas === "string"
        ? document.getElementById(boardCanvas)
        : boardCanvas instanceof HTMLCanvasElement
            ? boardCanvas
            : null;
    presenterIdentity = organizerIdentity || "";
    localIsPresenter = !!isOrganizer;
    localCanManageRoom = !!canManageRoom;
    screenShareApproved = !!initialScreenShareApproved;
    fileShareApproved = !!initialFileShareApproved;
    fileShareIdentities = new Set(Array.isArray(initialFileShareIdentities) ? initialFileShareIdentities : []);
    roomManagerIdentities = new Set(Array.isArray(managerIdentities) ? managerIdentities : []);
    whiteboardEditors = new Set(Array.isArray(initialWhiteboardEditors) ? initialWhiteboardEditors : []);
    room = new Room({
        adaptiveStream: true,
        dynacast: true,
        videoCaptureDefaults: { resolution: VideoPresets.h1080.resolution },
        publishDefaults: {
            audioPreset: AudioPresets.speech,
            videoEncoding: { maxBitrate: qualityBitrate(), maxFramerate: 30 },
            videoSimulcastLayers: [VideoPresets.h360, VideoPresets.h720],
            screenShareEncoding: ScreenSharePresets.h1080fps15.encoding,
            screenShareSimulcastLayers: [ScreenSharePresets.h720fps15, ScreenSharePresets.h360fps15]
        }
    });

    room.on(RoomEvent.TrackSubscribed, (track, _publication, participant) => addTile(track, participant));
    room.on(RoomEvent.TrackUnsubscribed, (track) => removeTile(track.sid));
    room.on(RoomEvent.DataReceived, receiveWhiteboardData);
    room.on(RoomEvent.DataReceived, receiveScreenShareData);
    room.on(RoomEvent.LocalTrackPublished, (publication) => {
        if (publication.track && publication.track.kind === Track.Kind.Video && [Track.Source.Camera, Track.Source.ScreenShare].includes(publication.source)) {
            addTile(publication.track, room.localParticipant, true);
        }
    });
    room.on(RoomEvent.LocalTrackUnpublished, (publication) => {
        removeTile(publication.trackSid);
        if (publication.source === Track.Source.ScreenShare) screenShareState(false);
    });
    room.on(RoomEvent.ParticipantConnected, participant => {
        reportParticipantMicrophones();
        if (isRoomManager() && participant.identity !== room.localParticipant.identity) {
            if (isPresenter()) void publishRoomControl({ type: "room-managers", identities: [...roomManagerIdentities] }, [participant.identity]);
            void sendWhiteboardSnapshot(participant.identity);
            if (recordingActive) void publishRecordingStatus(true, [participant.identity]);
            if (muteAllAnnounced) void publishRoomControl({ type: "mute-all-notice" }, [participant.identity]);
            if (sharedRoomFile) void publishRoomControl(sharedRoomFile, [participant.identity]);
        }
    });
    room.on(RoomEvent.ParticipantDisconnected, reportParticipantMicrophones);
    room.on(RoomEvent.TrackPublished, reportParticipantMicrophones);
    room.on(RoomEvent.TrackUnpublished, reportParticipantMicrophones);
    room.on(RoomEvent.TrackMuted, reportParticipantMicrophones);
    room.on(RoomEvent.TrackUnmuted, reportParticipantMicrophones);
    room.on(RoomEvent.Reconnecting, () => state("reconnecting"));
    room.on(RoomEvent.Reconnected, () => { state("connected"); reportParticipantMicrophones(); });
    room.on(RoomEvent.Disconnected, () => state("disconnected"));
    room.on(RoomEvent.ConnectionQualityChanged, (quality, participant) => {
        if (participant === room?.localParticipant) reportConnectionQuality(quality);
    });

    const configuration = iceServers && iceServers.length
        ? { rtcConfig: { iceServers: iceServers.map(s => ({ urls: s.urls, username: s.username, credential: s.credential })) } }
        : undefined;
    try {
        await room.connect(serverUrl, token, configuration);
    } catch (e) {
        console.error("LiveKit room connection failed", { serverUrl, error: e });
        room = null;
        return e && e.message ? e.message : "connect-failed";
    }

    // Use the connected identity as the canonical presenter identity. The API
    // authorizes the host role; relying on a separately formatted identity here
    // could leave the host's canvas inactive and make peers reject its messages.
    if (localIsPresenter) presenterIdentity = room.localParticipant.identity;

    state("connected");
    reportVideoProfile();
    // Failing to open a device must not block the meeting: the user can still listen and chat.
    // The presenter is always allowed to publish audio, and must not silently lose it to a stale UI value.
    await room.localParticipant.setMicrophoneEnabled(localIsPresenter || !!mic).catch(error => {
        console.warn("Unable to enable local microphone while joining", error);
    });
    await room.localParticipant.setCameraEnabled(!!camera).catch(() => { });
    await applyCameraQuality();
    setupWhiteboard();
    if (isRoomManager()) {
        if (isPresenter()) void announceRoomManagerIdentities();
        for (const participant of room.remoteParticipants.values()) {
            void sendWhiteboardSnapshot(participant.identity);
        }
    }
    reportParticipantMicrophones();
    syncMediaEmptyState();
    return "ok";
}

export async function setMic(on) {
    if (!room) return false;
    if (!on && isPresenter()) return false;
    try {
        const publication = await room.localParticipant.setMicrophoneEnabled(on);
        const enabled = isParticipantMicrophoneEnabled(room.localParticipant);
        reportParticipantMicrophones();
        return enabled;
    } catch (error) {
        console.warn("Unable to change local microphone state", error);
        return false;
    }
}

export function isMicEnabled() {
    return room ? isParticipantMicrophoneEnabled(room.localParticipant) : false;
}

/** Selects automatic, 1080p, 720p, or 480p camera capture/publishing. */
export async function setVideoQualityMode(mode) {
    videoQualityMode = ["auto", "1080", "720", "480"].includes(mode) ? mode : "auto";
    await applyCameraQuality();
    reportVideoProfile();
}

export async function setCamera(on) {
    if (!room) return false;
    try {
        await room.localParticipant.setCameraEnabled(on);
        await applyCameraQuality();
        return on;
    } catch {
        return !on;
    }
}

/** Starts or stops screen sharing. Returns whether sharing is on afterwards (the user can cancel the browser picker). */
export async function setScreenShare(on) {
    if (!room) return false;
    if (!isRoomManager() && !screenShareApproved) return false;
    try {
        await room.localParticipant.setScreenShareEnabled(on, {
            resolution: ScreenSharePresets.h1080fps15.resolution,
            contentHint: "detail",
            audio: false
        });
    } catch {
        return false;
    }
    screenShareState(on);
    return on;
}

let screenShareApproved = false;
let fileShareApproved = false;

export async function requestScreenShare() {
    return requestPermission("screen-share");
}

export async function requestPermission(capability) {
    if (!room || isRoomManager()) return false;
    // Broadcast requests to the room instead of targeting a cached manager list.
    // That list is sent asynchronously when participants join, so targeting it
    // can silently drop a request if the manager announcement has not arrived yet.
    const requestId = crypto.randomUUID();
    const sent = await publishRoomControl({
        type: "permission-request", requestId, capability,
        name: room.localParticipant.name || room.localParticipant.identity
    });
    if (!sent) return false;

    // publishData only confirms a local send, not that a manager received and
    // displayed the request. Wait for an explicit acknowledgement from a manager.
    pendingPermissionRequestTimers.set(requestId, setTimeout(() => {
        pendingPermissionRequestTimers.delete(requestId);
        dotnet?.invokeMethodAsync("OnPermissionRequestDeliveryFailed", capability)
            .catch(error => console.warn("Could not report undelivered room permission request", error));
    }, 15000));
    return true;
}

export async function decidePermission(identity, capability, allowed) {
    if (!room || !isRoomManager() || !["speak", "screen-share", "whiteboard", "file-share"].includes(capability)) return false;
    if (!room.remoteParticipants.has(identity)) return capability === "whiteboard";
    if (allowed && roomManagerIdentities.has(identity)) return false;
    if (capability === "whiteboard") {
        if (allowed) whiteboardEditors.add(identity);
        else whiteboardEditors.delete(identity);
        setupWhiteboard();
        return publishRoomControl({ type: "permission-decision", capability, identity, allowed: !!allowed });
    }
    if (capability === "file-share") {
        if (allowed) fileShareIdentities.add(identity);
        else fileShareIdentities.delete(identity);
        return publishRoomControl({ type: "permission-decision", capability, identity, allowed: !!allowed });
    }
    return publishRoomControl({ type: "permission-decision", capability, allowed: !!allowed }, [identity]);
}

export function setWhiteboardEditor(identity, allowed) {
    if (!room || !isRoomManager() || !identity) return false;
    if (allowed) whiteboardEditors.add(identity);
    else whiteboardEditors.delete(identity);
    setupWhiteboard();
    return true;
}

export async function announceRoomManagerIdentities() {
    if (!isPresenter()) return false;
    return publishRoomControl({ type: "room-managers", identities: [...roomManagerIdentities] });
}

/** Broadcasts a visible notice after the server has muted participants. */
export async function announceMuteAll() {
    if (!isPresenter()) return false;
    muteAllAnnounced = true;
    return publishRoomControl({ type: "mute-all-notice" });
}

export async function setRecordingStatus(active) {
    if (!room || !isPresenter()) return false;
    recordingActive = !!active;
    await publishRecordingStatus(recordingActive);
    return true;
}

/** Records the selected browser tab/screen locally; no media is sent to the server. */
export async function startLocalRecording(meetingId) {
    if (localRecorder) return "already-recording";
    if (!navigator.mediaDevices?.getDisplayMedia || !window.MediaRecorder) return "unsupported";

    let stream;
    try {
        stream = await navigator.mediaDevices.getDisplayMedia({
            video: { frameRate: { ideal: 30, max: 30 } },
            audio: true
        });
    } catch (error) {
        if (error?.name === "NotAllowedError" || error?.name === "AbortError") return "cancelled";
        return error?.name || "error";
    }

    const audioAvailable = stream.getAudioTracks().length > 0;
    localRecorder = { stream, meetingId: String(meetingId).replace(/[^a-zA-Z0-9-]/g, ""), part: 1, recorder: null, timer: null, rotate: false, finishing: false };
    stream.getVideoTracks()[0]?.addEventListener("ended", () => finishLocalRecording(), { once: true });
    try {
        startLocalRecordingPart(localRecorder);
    } catch (error) {
        stream.getTracks().forEach(track => track.stop());
        localRecorder = null;
        return error?.name || "recording-error";
    }
    return audioAvailable ? "started-audio" : "started-no-audio";
}

export async function stopLocalRecording() {
    finishLocalRecording();
}

function startLocalRecordingPart(state) {
    if (localRecorder !== state || state.finishing || !state.stream.active) return;
    const mimeType = ["video/webm;codecs=vp9,opus", "video/webm;codecs=vp8,opus", "video/webm", "video/mp4"]
        .find(type => MediaRecorder.isTypeSupported(type));
    state.recorder = new MediaRecorder(state.stream, mimeType ? { mimeType } : undefined);
    const recorder = state.recorder;
    const chunks = [];
    recorder.addEventListener("dataavailable", event => {
        if (event.data?.size) chunks.push(event.data);
    });
    recorder.addEventListener("error", () => finishLocalRecording(), { once: true });
    recorder.addEventListener("stop", () => {
        if (chunks.length) {
            const type = recorder.mimeType || chunks[0].type || "video/webm";
            downloadRecordingPart(new Blob(chunks, { type }), state, type);
            dotnet?.invokeMethodAsync("OnLocalRecordingPart", state.part);
            state.part++;
        }

        if (localRecorder !== state) return;
        if (state.rotate && !state.finishing && state.stream.active) {
            state.rotate = false;
            try {
                startLocalRecordingPart(state);
            } catch {
                finishLocalRecording();
            }
            return;
        }

        clearTimeout(state.timer);
        state.stream.getTracks().forEach(track => track.stop());
        localRecorder = null;
        dotnet?.invokeMethodAsync("OnLocalRecordingStatus", false, null);
    }, { once: true });

    recorder.start();
    state.timer = setTimeout(() => {
        if (localRecorder !== state || state.finishing || recorder.state !== "recording") return;
        state.rotate = true;
        recorder.stop();
    }, 30 * 60 * 1000);
}

function finishLocalRecording() {
    const state = localRecorder;
    if (!state || state.finishing) return;
    state.finishing = true;
    state.rotate = false;
    clearTimeout(state.timer);
    if (state.recorder?.state === "recording") state.recorder.stop();
    else {
        state.stream.getTracks().forEach(track => track.stop());
        localRecorder = null;
        dotnet?.invokeMethodAsync("OnLocalRecordingStatus", false, null);
    }
}

function downloadRecordingPart(blob, state, mimeType) {
    const extension = mimeType.includes("mp4") ? "mp4" : "webm";
    const part = String(state.part).padStart(3, "0");
    const stamp = new Date().toISOString().replace(/[:.]/g, "-");
    const anchor = document.createElement("a");
    const url = URL.createObjectURL(blob);
    anchor.href = url;
    anchor.download = `meeting-${state.meetingId}-part-${part}-${stamp}.${extension}`;
    anchor.style.display = "none";
    document.body.appendChild(anchor);
    anchor.click();
    anchor.remove();
    setTimeout(() => URL.revokeObjectURL(url), 60_000);
}

async function publishRecordingStatus(active, destinationIdentities) {
    if (!room || !isPresenter()) return;
    const bytes = new TextEncoder().encode(JSON.stringify({ type: "recording", active: !!active }));
    try {
        await room.localParticipant.publishData(bytes, { reliable: true, topic: screenShareTopic, destinationIdentities });
    } catch {
        // Recording itself is controlled by the server; a failed badge broadcast must not alter that state.
    }
}

export async function disconnect() {
    disposeRoomWindows();
    finishLocalRecording();
    if (room) {
        const old = room;
        room = null;
        await old.disconnect();
    }
    for (const timer of pendingPermissionRequestTimers.values()) clearTimeout(timer);
    pendingPermissionRequestTimers.clear();
    if (tiles) {
        tiles.replaceChildren();
    }
    expandedTile = null;
    whiteboardActive = false;
    whiteboardState = [];
    whiteboardRedoState = [];
    whiteboardDraft = null;
    whiteboardDrag = null;
    whiteboardSelection.clear();
    whiteboardMarquee = null;
    whiteboardSelectionClick = false;
    whiteboardPendingDelete = null;
    if (whiteboardKeyHandler) document.removeEventListener("keydown", whiteboardKeyHandler);
    whiteboardKeyHandler = null;
    presenterIdentity = "";
    localIsPresenter = false;
    screenShareApproved = false;
    fileShareApproved = false;
    whiteboardEditors = new Set();
    fileShareIdentities = new Set();
    muteAllAnnounced = false;
    whiteboardCanvas = null;
    sharedRoomFile = null;
}

export async function shareRoomFile(file) {
    if (!room || (!isRoomManager() && !fileShareApproved) || !file || file.type !== "file-share" || !file.id) return false;
    sharedRoomFile = file;
    return publishRoomControl(file);
}

export async function stopSharingRoomFile() {
    if (!room || !isRoomManager()) return;
    sharedRoomFile = null;
    await publishRoomControl({ type: "file-share-ended", id: null, fileName: "", contentType: "", sizeBytes: 0, presenter: "" });
}

export async function createRoomFileUrl(streamReference, contentType) {
    const bytes = await streamReference.arrayBuffer();
    return URL.createObjectURL(new Blob([bytes], { type: contentType || "application/octet-stream" }));
}

export function revokeRoomFileUrl(url) {
    if (typeof url === "string" && url.startsWith("blob:")) URL.revokeObjectURL(url);
}

function reportConnectionQuality(quality) {
    currentConnectionQuality = String(quality).toLowerCase();
    if (videoQualityMode === "auto") void applyCameraQuality();
    reportVideoProfile();
}

async function applyCameraQuality() {
    const camera = room?.localParticipant?.videoTrackPublications;
    if (!camera) return;
    // Quality controls apply only to this browser's published camera tracks.
    // Remote participants may have many active cameras; never renegotiate them here.
    const height = cameraHeight();
    const tracks = [...camera.values()]
        .filter(publication => publication.source === Track.Source.Camera && publication.track);
    const publications = tracks.filter(publication => publication.track?.mediaStreamTrack?.readyState === "live");
    const constraints = height ? {
        width: { ideal: Math.round(height * 16 / 9) },
        height: { ideal: height },
        frameRate: { ideal: 30, max: 30 }
    } : null;
    await Promise.all(publications.map(async publication => {
        try {
            const track = publication.track;
            const currentHeight = track.mediaStreamTrack?.getSettings?.().height;
            if (constraints && currentHeight !== height && typeof track.applyConstraints === "function") {
                await track.applyConstraints(constraints);
            }
        } catch (error) {
            console.warn("Could not adjust local camera resolution", error);
        }
    }));
    const updatedCamera = room?.localParticipant?.videoTrackPublications;
    if (!updatedCamera) return;
    const updatedTracks = [...updatedCamera.values()]
        .filter(publication => publication.source === Track.Source.Camera && publication.track?.sender);
    const maxBitrate = qualityBitrate();
    await Promise.all(updatedTracks.map(async publication => {
        try {
            const sender = publication.track.sender;
            const parameters = sender.getParameters();
            if (!parameters.encodings?.length) parameters.encodings = [{}];
            // Keep the same cap on each simulcast layer: splitting a total budget
            // across layers would starve the high-resolution layer (or exceed it).
            for (const encoding of parameters.encodings) encoding.maxBitrate = maxBitrate;
            await sender.setParameters(parameters);
        } catch {
            // Some browsers restrict sender parameter updates; keep the call connected.
        }
    }));
}

function cameraHeight() {
    if (videoQualityMode === "1080") return 1080;
    if (videoQualityMode === "720") return 720;
    if (videoQualityMode === "480") return 480;
    if (currentConnectionQuality === "poor" || currentConnectionQuality === "lost") return 480;
    if (currentConnectionQuality === "good") return 720;
    return 1080;
}

function qualityBitrate() {
    if (cameraHeight() === 480) return 500_000;
    if (cameraHeight() === 720) return 1_500_000;
    return 3_000_000;
}

function reportVideoProfile() {
    if (!dotnet) return;
    const height = cameraHeight();
    const profile = `${videoQualityMode === "auto" ? "خودکار" : "دستی"} · ${height}p`;
    dotnet.invokeMethodAsync("OnConnectionQuality", currentConnectionQuality, profile);
}

function isPresenter() {
    // The API has already authorized the local participant and the room role is
    // passed by the Blazor page. Do not re-derive authorization from LiveKit's
    // identity string here; an identity-format difference must not disable the
    // organizer's local canvas handlers.
    return !!room && localIsPresenter;
}

function isRoomManager() {
    return isPresenter() || (!!room && localCanManageRoom);
}

function canEditWhiteboard() {
    return isRoomManager() || (!!room && whiteboardEditors.has(room.localParticipant.identity));
}

function setupWhiteboard(attempt = 0) {
    if (!(whiteboardCanvas instanceof HTMLCanvasElement) || !room) return;
    // The canvas is rendered conditionally when the room becomes active. Blazor can
    // finish that render just after the LiveKit connection, so don't bind handlers
    // to an ElementReference that hasn't been attached to the document yet.
    const bounds = whiteboardCanvas.getBoundingClientRect();
    if (!whiteboardCanvas.isConnected || bounds.width === 0 || bounds.height === 0) {
        if (attempt < 30) requestAnimationFrame(() => setupWhiteboard(attempt + 1));
        return;
    }

    whiteboardActive = canEditWhiteboard();
    whiteboardCanvas.width = 1600;
    whiteboardCanvas.height = 900;
    whiteboardCanvas.style.background = "#fff";
    drawWhiteboard();
    whiteboardCanvas.onpointerdown = whiteboardActive ? beginWhiteboardStroke : null;
    whiteboardCanvas.onpointermove = whiteboardActive ? continueWhiteboardStroke : null;
    whiteboardCanvas.onpointerup = whiteboardActive ? finishWhiteboardStroke : null;
    whiteboardCanvas.onpointercancel = whiteboardCanvas.onpointerup;
    whiteboardCanvas.tabIndex = 0;
    if (whiteboardKeyHandler) document.removeEventListener("keydown", whiteboardKeyHandler);
    whiteboardKeyHandler = event => {
        const target = event.target;
        if ((event.key === "Delete" || event.key === "Backspace") && whiteboardSelection.size
            && !(target instanceof Element && target.closest("input,textarea,select,[contenteditable='true']"))) {
            event.preventDefault();
            void deleteWhiteboardSelection();
        }
    };
    document.addEventListener("keydown", whiteboardKeyHandler);
    whiteboardCanvas.style.touchAction = whiteboardActive ? "none" : "pan-y";
    whiteboardCanvas.style.zIndex = "3";
    whiteboardCanvas.style.cursor = whiteboardTool === "text" || whiteboardTool === "sticky" ? "text" : whiteboardTool === "select" ? "grab" : whiteboardTool === "eraser" ? "not-allowed" : "crosshair";
}

export function setWhiteboardText(text) {
    if (!canEditWhiteboard() || !whiteboardCanvas || typeof text !== "string") return false;
    const value = text.trim().slice(0, 500);
    if (!value) return false;
    const item = { id: `${Date.now()}-${Math.random().toString(36).slice(2)}`, kind: "text", text: value, x: 0.05, y: 0.05, color: whiteboardCanvas.dataset.penColor || "#17324D", width: whiteboardStrokeWidth };
    addWhiteboardItem(item);
    drawWhiteboard();
    void publishWhiteboardMessage({ type: "item", item });
    return true;
}

export function setWhiteboardTool(toolOrColor) {
    if (!canEditWhiteboard()) return false;
    if (typeof toolOrColor === "string" && /^#[0-9a-f]{6}$/i.test(toolOrColor)) {
        whiteboardCanvas?.setAttribute("data-pen-color", toolOrColor);
        return true;
    }
    const tools = ["select", "pen", "text", "sticky", "eraser", "line", "rectangle", "circle", "triangle", "arrow", "diamond", "pentagon", "hexagon", "star", "person", "user", "monitor", "laptop", "database", "cloud"];
    if (!tools.includes(toolOrColor)) return false;
    whiteboardTool = toolOrColor;
    if (whiteboardCanvas) whiteboardCanvas.style.cursor = toolOrColor === "text" || toolOrColor === "sticky" ? "text" : toolOrColor === "select" ? "grab" : toolOrColor === "eraser" ? "not-allowed" : "crosshair";
    return true;
}

export function setWhiteboardStrokeWidth(width) {
    if (!canEditWhiteboard()) return false;
    const value = Number(width);
    if (!Number.isFinite(value)) return false;
    whiteboardStrokeWidth = Math.max(1, Math.min(16, Math.round(value)));
    return true;
}

export function setWhiteboardFillColor(color) {
    if (!canEditWhiteboard() || typeof color !== "string" || !/^#[0-9a-f]{6}$/i.test(color)) return false;
    whiteboardFillColor = color;
    return true;
}

export function setWhiteboardFillEnabled(enabled) {
    if (!canEditWhiteboard()) return false;
    whiteboardFillEnabled = !!enabled;
    return true;
}

export function exportWhiteboard() {
    if (!whiteboardCanvas) return false;
    const link = document.createElement("a");
    link.download = `whiteboard-${new Date().toISOString().replace(/[:.]/g, "-")}.png`;
    link.href = whiteboardCanvas.toDataURL("image/png");
    link.click();
    return true;
}

export async function clearWhiteboard() {
    if (!canEditWhiteboard()) return false;
    whiteboardState = [];
    whiteboardRedoState = [];
    whiteboardSelection.clear();
    whiteboardPendingDelete = null;
    drawWhiteboard();
    await publishWhiteboardMessage({ type: "clear" });
    return true;
}

export async function undoWhiteboard() {
    if (!canEditWhiteboard() || (!whiteboardState.length && !whiteboardPendingDelete)) return false;
    if (whiteboardPendingDelete?.length) {
        const items = whiteboardPendingDelete;
        whiteboardPendingDelete = null;
        for (const item of items) whiteboardState.splice(Math.min(item.index, whiteboardState.length), 0, item.value);
        whiteboardRedoState = [{ batch: items.map(entry => entry.value) }];
        drawWhiteboard();
        await publishWhiteboardMessage({ type: "restore-items", items: items.map(entry => entry.value) });
        return true;
    }
    const undone = whiteboardState.pop();
    whiteboardSelection.delete(undone.id);
    whiteboardRedoState = [undone];
    drawWhiteboard();
    await publishWhiteboardMessage({ type: "undo" });
    return true;
}

export async function redoWhiteboard() {
    if (!canEditWhiteboard() || !whiteboardRedoState.length) return false;
    const item = whiteboardRedoState.pop();
    if (item?.batch) {
        const ids = new Set(item.batch.map(entry => entry.id));
        const removed = whiteboardState.map((value, index) => ({ value, index })).filter(entry => ids.has(entry.value.id));
        whiteboardState = whiteboardState.filter(entry => !ids.has(entry.id));
        whiteboardPendingDelete = removed;
        drawWhiteboard();
        await publishWhiteboardMessage({ type: "redo-delete", ids: [...ids] });
        return true;
    }
    if (whiteboardState.length >= 300) whiteboardState.shift();
    whiteboardState.push(item);
    drawWhiteboard();
    await publishWhiteboardMessage({ type: "redo", item });
    return true;
}

export async function deleteWhiteboardSelection() {
    if (!canEditWhiteboard() || !whiteboardSelection.size) return false;
    const ids = [...whiteboardSelection];
    const removed = whiteboardState.map((value, index) => ({ value, index })).filter(entry => whiteboardSelection.has(entry.value.id));
    whiteboardRedoState = [];
    whiteboardState = whiteboardState.filter(item => !whiteboardSelection.has(item.id));
    whiteboardPendingDelete = removed;
    whiteboardSelection.clear();
    drawWhiteboard();
    await publishWhiteboardMessage({ type: "delete-items", ids });
    return true;
}

async function sendWhiteboardSnapshot(identity) {
    await publishWhiteboardMessage({ type: "snapshot-start" }, [identity]);
    for (const item of whiteboardState) {
        if (item.kind === "pen") await publishWhiteboardMessage({ type: "stroke", stroke: item }, [identity]);
        else await publishWhiteboardMessage({ type: "item", item }, [identity]);
    }
}

function whiteboardPoint(event) {
    const rect = whiteboardCanvas.getBoundingClientRect();
    return {
        x: Math.max(0, Math.min(1, (event.clientX - rect.left) / rect.width)),
        y: Math.max(0, Math.min(1, (event.clientY - rect.top) / rect.height))
    };
}

function beginWhiteboardStroke(event) {
    if (!canEditWhiteboard() || event.button !== 0) return;
    event.preventDefault();
    const point = whiteboardPoint(event);
    const color = whiteboardCanvas.dataset.penColor || "#17324D";
    if (whiteboardTool === "select") {
        const resizeHandle = getWhiteboardResizeHandle(point);
        if (resizeHandle) {
            whiteboardCanvas.focus({ preventScroll: true });
            whiteboardCanvas.setPointerCapture(event.pointerId);
            const selectedItems = whiteboardState.filter(candidate => whiteboardSelection.has(candidate.id));
            whiteboardDrag = { resize: resizeHandle.name, start: point, bounds: selectionBounds(selectedItems), items: selectedItems.map(item => ({ item, original: structuredClone(item) })) };
            return;
        }
        const item = [...whiteboardState].reverse().find(candidate => hitWhiteboardItem(candidate, point));
        whiteboardCanvas.focus({ preventScroll: true });
        whiteboardCanvas.setPointerCapture(event.pointerId);
        if (!item) {
            if (!event.shiftKey) whiteboardSelection.clear();
            whiteboardMarquee = { start: point, current: point, additive: event.shiftKey, originalSelection: event.shiftKey ? new Set(whiteboardSelection) : new Set() };
            drawWhiteboard();
            return;
        }
        if (event.shiftKey) {
            if (whiteboardSelection.has(item.id)) whiteboardSelection.delete(item.id);
            else whiteboardSelection.add(item.id);
            whiteboardDrag = null;
            whiteboardSelectionClick = true;
            drawWhiteboard();
            return;
        }
        if (!whiteboardSelection.has(item.id)) {
            whiteboardSelection.clear();
            whiteboardSelection.add(item.id);
        }
        const selectedItems = whiteboardState.filter(candidate => whiteboardSelection.has(candidate.id));
        whiteboardDrag = { items: selectedItems.map(selected => ({ item: selected, original: structuredClone(selected) })), start: point };
        whiteboardCanvas.style.cursor = "grabbing";
        return;
    }
    whiteboardRedoState = [];
    if (whiteboardTool === "eraser") {
        whiteboardCanvas.setPointerCapture(event.pointerId);
        whiteboardDrag = { erase: new Set(), originalItems: whiteboardState.map((value, index) => ({ value, index })) };
        eraseWhiteboardAt(point);
        return;
    }
    if (whiteboardTool === "text") {
        openWhiteboardTextEditor(point, color);
        consumeWhiteboardTool();
        return;
    }
    if (whiteboardTool === "sticky") {
        openWhiteboardTextEditor(point, color, true);
        consumeWhiteboardTool();
        return;
    }
    if (["person", "user", "monitor", "laptop", "database", "cloud"].includes(whiteboardTool)) {
        const sizes = { person: [.1, .2], user: [.12, .14], monitor: [.19, .15], laptop: [.19, .15], database: [.14, .18], cloud: [.18, .12] };
        const [w, h] = sizes[whiteboardTool];
        const item = { id: `${Date.now()}-${Math.random().toString(36).slice(2)}`, kind: "icon", icon: whiteboardTool, x: Math.max(0, Math.min(1 - w, point.x - w / 2)), y: Math.max(0, Math.min(1 - h, point.y - h / 2)), w, h, color, width: whiteboardStrokeWidth };
        addWhiteboardItem(item);
        whiteboardSelection = new Set([item.id]);
        drawWhiteboard();
        void publishWhiteboardMessage({ type: "item", item });
        consumeWhiteboardTool();
        return;
    }
    whiteboardCanvas.setPointerCapture(event.pointerId);
    if (whiteboardTool !== "pen") {
        whiteboardDraft = { id: `${Date.now()}-${Math.random().toString(36).slice(2)}`, kind: "shape", shape: whiteboardTool, color, fillColor: whiteboardFillColor, filled: whiteboardFillEnabled, width: whiteboardStrokeWidth, x: point.x, y: point.y, w: 0, h: 0 };
        return;
    }
    const stroke = { id: `${Date.now()}-${Math.random().toString(36).slice(2)}`, kind: "pen", color, width: whiteboardStrokeWidth, points: [point] };
    addWhiteboardItem(stroke);
    void publishWhiteboardMessage({ type: "stroke-start", stroke: { ...stroke, points: stroke.points.slice() } });
    drawWhiteboard();
}

function openWhiteboardTextEditor(point, color, sticky = false) {
    const stage = whiteboardCanvas?.parentElement;
    if (!stage) return;
    stage.querySelector(".ksc-whiteboard-text-editor")?.remove();
    const rect = whiteboardCanvas.getBoundingClientRect();
    const editor = document.createElement("textarea");
    editor.className = `ksc-whiteboard-text-editor${sticky ? " ksc-whiteboard-sticky-editor" : ""}`;
    editor.setAttribute("aria-label", sticky ? "متن یادداشت چسبان" : "نوشتن متن روی وایت‌برد");
    editor.placeholder = sticky ? "یادداشت شما…" : "اینجا بنویسید…";
    editor.dir = "auto";
    editor.maxLength = 500;
    editor.style.left = `${Math.min(point.x, Math.max(0, 1 - (sticky ? .22 : .45))) * rect.width}px`;
    editor.style.top = `${Math.min(point.y, Math.max(0, 1 - (sticky ? .2 : .08))) * rect.height}px`;
    stage.appendChild(editor);
    editor.focus();
    let finished = false;
    const finish = commit => {
        if (finished) return;
        finished = true;
        const text = editor.value.trim();
        editor.remove();
        if (!commit || !text) return;
        const item = sticky
            ? { id: `${Date.now()}-${Math.random().toString(36).slice(2)}`, kind: "sticky", text, x: Math.min(point.x, .78), y: Math.min(point.y, .8), w: .22, h: .2, color, fillColor: whiteboardFillColor === "#dbeafe" ? "#fff2a8" : whiteboardFillColor, width: whiteboardStrokeWidth }
            : { id: `${Date.now()}-${Math.random().toString(36).slice(2)}`, kind: "text", text, x: point.x, y: point.y, color, width: whiteboardStrokeWidth };
        addWhiteboardItem(item);
        whiteboardSelection = new Set([item.id]);
        drawWhiteboard();
        void publishWhiteboardMessage({ type: "item", item });
    };
    editor.addEventListener("keydown", event => {
        if (event.key === "Escape") { event.preventDefault(); finish(false); }
        else if (event.key === "Enter" && (event.ctrlKey || event.metaKey)) { event.preventDefault(); finish(true); }
    });
    editor.addEventListener("blur", () => finish(true), { once: true });
}

function continueWhiteboardStroke(event) {
    if (!canEditWhiteboard()) return;
    if (!whiteboardCanvas.hasPointerCapture(event.pointerId)) {
        if (whiteboardTool === "select") {
            const handle = getWhiteboardResizeHandle(whiteboardPoint(event));
            const cursors = { nw: "nwse-resize", se: "nwse-resize", ne: "nesw-resize", sw: "nesw-resize", n: "ns-resize", s: "ns-resize", e: "ew-resize", w: "ew-resize" };
            whiteboardCanvas.style.cursor = handle ? cursors[handle.name] : "grab";
        }
        return;
    }
    if (whiteboardDrag) {
        if (whiteboardDrag.erase) {
            eraseWhiteboardAt(whiteboardPoint(event));
            return;
        }
        if (whiteboardDrag.resize) {
            resizeWhiteboardSelection(whiteboardPoint(event));
            drawWhiteboard();
            return;
        }
        const point = whiteboardPoint(event);
        let dx = point.x - whiteboardDrag.start.x;
        let dy = point.y - whiteboardDrag.start.y;
        const bounds = whiteboardDrag.items.map(({ original }) => whiteboardItemBounds(original));
        dx = Math.max(-Math.min(...bounds.map(bound => bound.minX)), Math.min(1 - Math.max(...bounds.map(bound => bound.maxX)), dx));
        dy = Math.max(-Math.min(...bounds.map(bound => bound.minY)), Math.min(1 - Math.max(...bounds.map(bound => bound.maxY)), dy));
        for (const { item, original } of whiteboardDrag.items) translateWhiteboardItem(item, original, dx, dy);
        drawWhiteboard();
        return;
    }
    if (whiteboardSelectionClick) {
        return;
    }
    if (whiteboardMarquee) {
        whiteboardSelectionClick = false;
        whiteboardMarquee.current = whiteboardPoint(event);
        const rect = normalizedRect(whiteboardMarquee.start, whiteboardMarquee.current);
        const within = whiteboardState.filter(item => {
            const bounds = whiteboardItemBounds(item);
            return bounds.minX >= rect.left && bounds.maxX <= rect.right && bounds.minY >= rect.top && bounds.maxY <= rect.bottom;
        }).map(item => item.id);
        whiteboardSelection = whiteboardMarquee.additive
            ? new Set([...whiteboardMarquee.originalSelection, ...within])
            : new Set(within);
        drawWhiteboard();
        return;
    }
    if (whiteboardTool === "select") return;
    if (whiteboardDraft) {
        const point = whiteboardPoint(event);
        whiteboardDraft.w = point.x - whiteboardDraft.x;
        whiteboardDraft.h = point.y - whiteboardDraft.y;
        drawWhiteboard();
        return;
    }
    const stroke = whiteboardState[whiteboardState.length - 1];
    if (!stroke || stroke.points.length >= 180) return;
    const point = whiteboardPoint(event);
    const previous = stroke.points[stroke.points.length - 1];
    if (Math.hypot(point.x - previous.x, point.y - previous.y) < 0.005) return;
    stroke.points.push(point);
    if (stroke.points.length % 8 === 0) publishStrokePoints(stroke, stroke.points.slice(-8));
    drawWhiteboard();
}

function finishWhiteboardStroke(event) {
    if (!canEditWhiteboard() || !whiteboardCanvas.hasPointerCapture(event.pointerId)) return;
    whiteboardCanvas.releasePointerCapture(event.pointerId);
    if (whiteboardSelectionClick) {
        whiteboardSelectionClick = false;
        drawWhiteboard();
        return;
    }
    if (whiteboardDrag?.resize) {
        const moved = whiteboardDrag.items;
        whiteboardDrag = null;
        whiteboardCanvas.style.cursor = "grab";
        for (const { item, original } of moved) {
            if (JSON.stringify(item) !== JSON.stringify(original)) {
                whiteboardRedoState = [];
                void publishWhiteboardMessage({ type: "item", item });
            }
        }
        drawWhiteboard();
        return;
    }
    if (whiteboardDrag) {
        if (whiteboardDrag.erase) {
            const ids = [...whiteboardDrag.erase];
            const originalItems = whiteboardDrag.originalItems;
            whiteboardDrag = null;
            if (ids.length) {
                const removed = new Set(ids);
                whiteboardPendingDelete = originalItems.filter(entry => removed.has(entry.value.id));
                void publishWhiteboardMessage({ type: "delete-items", ids });
            }
            drawWhiteboard();
            return;
        }
        const moved = whiteboardDrag.items;
        whiteboardDrag = null;
        whiteboardCanvas.style.cursor = "grab";
        for (const { item, original } of moved) {
            if (JSON.stringify(item) !== JSON.stringify(original)) {
                whiteboardRedoState = [];
                void publishWhiteboardMessage({ type: "item", item });
            }
        }
        drawWhiteboard();
        return;
    }
    if (whiteboardMarquee) {
        whiteboardMarquee = null;
        drawWhiteboard();
        return;
    }
    if (whiteboardDraft) {
        const item = whiteboardDraft;
        whiteboardDraft = null;
        if (Math.abs(item.w) + Math.abs(item.h) > 0.003) {
            addWhiteboardItem(item);
            whiteboardSelection = new Set([item.id]);
            void publishWhiteboardMessage({ type: "item", item });
            consumeWhiteboardTool();
        }
        drawWhiteboard();
        return;
    }
    const stroke = whiteboardState[whiteboardState.length - 1];
    if (stroke && stroke.points.length % 8 !== 0) void publishStrokePoints(stroke, stroke.points.slice(stroke.points.length - (stroke.points.length % 8)));
}

function publishStrokePoints(stroke, points) {
    return publishWhiteboardMessage({ type: "stroke-append", id: stroke.id, points });
}

function drawWhiteboard() {
    if (!whiteboardCanvas) return;
    const context = whiteboardCanvas.getContext("2d", { alpha: true });
    if (!context) return;
    const width = whiteboardCanvas.width;
    const height = whiteboardCanvas.height;
    context.clearRect(0, 0, width, height);
    context.fillStyle = "#ffffff";
    context.fillRect(0, 0, width, height);
    context.lineCap = "round";
    context.lineJoin = "round";
    for (const item of whiteboardState) drawWhiteboardItem(context, item, width, height);
    if (whiteboardDraft) drawWhiteboardItem(context, whiteboardDraft, width, height);
    drawWhiteboardSelection(context, width, height);
}

function drawWhiteboardSelection(context, width, height) {
    context.save();
    context.strokeStyle = "#2563eb";
    context.lineWidth = 2;
    context.setLineDash([8, 5]);
    if (whiteboardSelection.size) {
        const bounds = selectionBounds(whiteboardState.filter(item => whiteboardSelection.has(item.id)));
        if (bounds) {
            const left = bounds.minX * width, top = bounds.minY * height;
            const boxWidth = (bounds.maxX - bounds.minX) * width, boxHeight = (bounds.maxY - bounds.minY) * height;
            context.strokeRect(left, top, boxWidth, boxHeight);
            context.setLineDash([]);
            context.fillStyle = "#ffffff";
            context.strokeStyle = "#2563eb";
            context.lineWidth = 2;
            const handles = [{ x: left, y: top }, { x: left + boxWidth / 2, y: top }, { x: left + boxWidth, y: top }, { x: left + boxWidth, y: top + boxHeight / 2 }, { x: left + boxWidth, y: top + boxHeight }, { x: left + boxWidth / 2, y: top + boxHeight }, { x: left, y: top + boxHeight }, { x: left, y: top + boxHeight / 2 }];
            for (const handle of handles) {
                context.beginPath();
                context.rect(handle.x - 7, handle.y - 7, 14, 14);
                context.fill();
                context.stroke();
            }
        }
    }
    if (whiteboardMarquee) {
        const rect = normalizedRect(whiteboardMarquee.start, whiteboardMarquee.current);
        context.fillStyle = "rgb(37 99 235 / .12)";
        context.fillRect(rect.left * width, rect.top * height, (rect.right - rect.left) * width, (rect.bottom - rect.top) * height);
        context.strokeRect(rect.left * width, rect.top * height, (rect.right - rect.left) * width, (rect.bottom - rect.top) * height);
    }
    context.restore();
}

function selectionBounds(items) {
    if (!items.length) return null;
    const bounds = items.map(whiteboardItemBounds);
    return {
        minX: Math.min(...bounds.map(bound => bound.minX)),
        minY: Math.min(...bounds.map(bound => bound.minY)),
        maxX: Math.max(...bounds.map(bound => bound.maxX)),
        maxY: Math.max(...bounds.map(bound => bound.maxY))
    };
}

function getWhiteboardResizeHandle(point) {
    if (!whiteboardSelection.size) return null;
    const bounds = selectionBounds(whiteboardState.filter(item => whiteboardSelection.has(item.id)));
    if (!bounds) return null;
    const handles = [
        { name: "nw", x: bounds.minX, y: bounds.minY }, { name: "n", x: (bounds.minX + bounds.maxX) / 2, y: bounds.minY }, { name: "ne", x: bounds.maxX, y: bounds.minY },
        { name: "e", x: bounds.maxX, y: (bounds.minY + bounds.maxY) / 2 }, { name: "se", x: bounds.maxX, y: bounds.maxY }, { name: "s", x: (bounds.minX + bounds.maxX) / 2, y: bounds.maxY },
        { name: "sw", x: bounds.minX, y: bounds.maxY }, { name: "w", x: bounds.minX, y: (bounds.minY + bounds.maxY) / 2 }
    ];
    return handles.find(handle => Math.hypot((point.x - handle.x) * whiteboardCanvas.width, (point.y - handle.y) * whiteboardCanvas.height) <= 14) || null;
}

function resizeWhiteboardSelection(point) {
    const drag = whiteboardDrag;
    const original = drag.bounds;
    const minSize = .006;
    const next = {
        minX: drag.resize.includes("w") ? Math.max(0, Math.min(point.x, original.maxX - minSize)) : original.minX,
        maxX: drag.resize.includes("e") ? Math.min(1, Math.max(point.x, original.minX + minSize)) : original.maxX,
        minY: drag.resize.includes("n") ? Math.max(0, Math.min(point.y, original.maxY - minSize)) : original.minY,
        maxY: drag.resize.includes("s") ? Math.min(1, Math.max(point.y, original.minY + minSize)) : original.maxY
    };
    const width = Math.max(.006, original.maxX - original.minX), height = Math.max(.006, original.maxY - original.minY);
    const scaleX = Math.max(.08, (next.maxX - next.minX) / width), scaleY = Math.max(.08, (next.maxY - next.minY) / height);
    for (const { item, original: source } of drag.items) {
        if (source.kind === "shape" || source.kind === "icon" || source.kind === "sticky") {
            const x1 = next.minX + (source.x - original.minX) * scaleX;
            const y1 = next.minY + (source.y - original.minY) * scaleY;
            const x2 = next.minX + (source.x + source.w - original.minX) * scaleX;
            const y2 = next.minY + (source.y + source.h - original.minY) * scaleY;
            item.x = x1; item.y = y1; item.w = x2 - x1; item.h = y2 - y1;
        } else if (source.kind === "pen") {
            item.points = source.points.map(point => ({ x: next.minX + (point.x - original.minX) * scaleX, y: next.minY + (point.y - original.minY) * scaleY }));
        } else {
            item.x = next.minX + (source.x - original.minX) * scaleX;
            item.y = next.minY + (source.y - original.minY) * scaleY;
            if (source.kind === "text") item.fontSize = Math.max(12, (source.fontSize || 32) * Math.min(scaleX, scaleY));
            else item.width = Math.max(1, source.width * Math.min(scaleX, scaleY));
        }
    }
}

function consumeWhiteboardTool() {
    if (["line", "rectangle", "circle", "triangle", "arrow", "diamond", "pentagon", "hexagon", "star", "person", "user", "monitor", "laptop", "database", "cloud"].includes(whiteboardTool)) {
        whiteboardTool = "select";
        if (whiteboardCanvas) whiteboardCanvas.style.cursor = "grab";
        dotnet?.invokeMethodAsync("OnWhiteboardToolConsumed", "select");
    }
}

function drawWhiteboardItem(context, item, width, height) {
    context.strokeStyle = item.color || "#17324D";
    context.fillStyle = item.color || "#17324D";
    context.lineWidth = item.width || whiteboardStrokeWidth;
    if (item.kind === "sticky") {
        const x = item.x * width, y = item.y * height, w = item.w * width, h = item.h * height;
        context.save();
        context.fillStyle = item.fillColor || "#fff2a8";
        context.strokeStyle = item.color || "#a87912";
        context.lineWidth = Math.max(1, item.width || 2);
        context.fillRect(x, y, w, h);
        context.strokeRect(x, y, w, h);
        context.font = `${Math.max(14, Math.min(22, h * .14))}px Vazirmatn, sans-serif`;
        context.textBaseline = "top";
        context.direction = "rtl";
        const lines = wrapWhiteboardText(context, item.text || "", w - 20);
        lines.slice(0, 8).forEach((line, index) => context.fillText(line, x + w - 10, y + 10 + index * Math.max(20, h * .14), w - 20));
        context.restore();
        return;
    }
    if (item.kind === "text") {
        context.font = `${item.fontSize || 32}px Vazirmatn, sans-serif`;
        context.textBaseline = "top";
        context.direction = "rtl";
        context.fillText(item.text || "", item.x * width, item.y * height, width * 0.45);
        return;
    }
    if (item.kind === "icon") {
        drawWhiteboardIcon(context, item, width, height);
        return;
    }
    if (item.kind === "shape") {
        const x = item.x * width;
        const y = item.y * height;
        const w = item.w * width;
        const h = item.h * height;
        context.beginPath();
        if (item.shape === "rectangle") context.rect(x, y, w, h);
        else if (item.shape === "circle") context.ellipse(x + w / 2, y + h / 2, Math.abs(w / 2), Math.abs(h / 2), 0, 0, Math.PI * 2);
        else if (["triangle", "diamond", "pentagon", "hexagon", "star"].includes(item.shape)) {
            const vertices = whiteboardPolygonVertices(item);
            if (vertices.length) {
                context.moveTo(vertices[0].x * width, vertices[0].y * height);
                for (const vertex of vertices.slice(1)) context.lineTo(vertex.x * width, vertex.y * height);
                context.closePath();
            }
        } else if (item.shape === "arrow") {
            context.moveTo(x, y);
            context.lineTo(x + w, y + h);
            const angle = Math.atan2(h, w);
            const size = 18;
            context.lineTo(x + w - size * Math.cos(angle - Math.PI / 6), y + h - size * Math.sin(angle - Math.PI / 6));
            context.moveTo(x + w, y + h);
            context.lineTo(x + w - size * Math.cos(angle + Math.PI / 6), y + h - size * Math.sin(angle + Math.PI / 6));
        } else {
            context.moveTo(x, y);
            context.lineTo(x + w, y + h);
        }
        if (item.filled && ["rectangle", "circle", "triangle", "diamond", "pentagon", "hexagon", "star"].includes(item.shape)) {
            context.fillStyle = item.fillColor || "#dbeafe";
            context.fill();
        }
        context.stroke();
        return;
    }
    if (!item.points?.length) return;
    context.beginPath();
    context.moveTo(item.points[0].x * width, item.points[0].y * height);
    for (const point of item.points.slice(1)) context.lineTo(point.x * width, point.y * height);
    if (item.points.length === 1) context.lineTo(item.points[0].x * width + 0.1, item.points[0].y * height + 0.1);
    context.stroke();
}

function eraseWhiteboardAt(point) {
    const item = [...whiteboardState].reverse().find(candidate => hitWhiteboardItem(candidate, point));
    if (!item || whiteboardDrag?.erase.has(item.id)) return;
    whiteboardDrag.erase.add(item.id);
    whiteboardState = whiteboardState.filter(candidate => candidate.id !== item.id);
    whiteboardSelection.delete(item.id);
    drawWhiteboard();
}

function wrapWhiteboardText(context, text, maxWidth) {
    const result = [];
    for (const paragraph of String(text).split("\n")) {
        let line = "";
        for (const word of paragraph.split(/\s+/)) {
            const next = line ? `${line} ${word}` : word;
            if (line && context.measureText(next).width > maxWidth) { result.push(line); line = word; }
            else line = next;
        }
        result.push(line);
    }
    return result;
}

function drawWhiteboardIcon(context, item, width, height) {
    const x = item.x * width, y = item.y * height, w = item.w * width, h = item.h * height;
    const cx = x + w / 2;
    context.save();
    context.strokeStyle = item.color || "#17324D";
    context.fillStyle = "#ffffff";
    context.lineWidth = Math.max(2, item.width || 4);
    context.lineCap = "round";
    context.lineJoin = "round";
    context.beginPath();
    if (item.icon === "person") {
        context.arc(cx, y + h * .17, w * .13, 0, Math.PI * 2);
        context.moveTo(cx, y + h * .34); context.lineTo(cx, y + h * .69);
        context.moveTo(x + w * .19, y + h * .48); context.lineTo(x + w * .81, y + h * .48);
        context.moveTo(cx, y + h * .69); context.lineTo(x + w * .23, y + h * .96);
        context.moveTo(cx, y + h * .69); context.lineTo(x + w * .77, y + h * .96);
    } else if (item.icon === "user") {
        context.arc(cx, y + h * .3, Math.min(w, h) * .18, 0, Math.PI * 2);
        context.moveTo(x + w * .16, y + h * .9);
        context.bezierCurveTo(x + w * .18, y + h * .57, x + w * .82, y + h * .57, x + w * .84, y + h * .9);
        context.closePath();
    } else if (item.icon === "monitor") {
        context.roundRect(x + w * .06, y + h * .05, w * .88, h * .68, Math.min(9, w * .04));
        context.moveTo(cx, y + h * .73); context.lineTo(cx, y + h * .91);
        context.moveTo(x + w * .32, y + h * .92); context.lineTo(x + w * .68, y + h * .92);
    } else if (item.icon === "laptop") {
        context.roundRect(x + w * .12, y + h * .05, w * .76, h * .68, Math.min(8, w * .04));
        context.moveTo(x + w * .02, y + h * .83); context.lineTo(x + w * .98, y + h * .83);
        context.lineTo(x + w * .88, y + h * .96); context.lineTo(x + w * .12, y + h * .96); context.closePath();
    } else if (item.icon === "database") {
        context.ellipse(cx, y + h * .17, w * .42, h * .14, 0, 0, Math.PI * 2);
        context.moveTo(x + w * .08, y + h * .17); context.lineTo(x + w * .08, y + h * .82);
        context.ellipse(cx, y + h * .82, w * .42, h * .14, 0, 0, Math.PI);
        context.moveTo(x + w * .92, y + h * .17); context.lineTo(x + w * .92, y + h * .82);
        context.moveTo(x + w * .08, y + h * .48); context.bezierCurveTo(x + w * .25, y + h * .67, x + w * .75, y + h * .67, x + w * .92, y + h * .48);
    } else if (item.icon === "cloud") {
        context.moveTo(x + w * .2, y + h * .78);
        context.arc(x + w * .22, y + h * .59, w * .17, Math.PI * .52, Math.PI * 1.52);
        context.arc(x + w * .47, y + h * .39, w * .22, Math.PI, Math.PI * 1.86);
        context.arc(x + w * .73, y + h * .58, w * .2, Math.PI * 1.2, Math.PI * 1.96);
        context.lineTo(x + w * .8, y + h * .78);
        context.closePath();
    }
    context.stroke();
    context.restore();
}

function hitWhiteboardItem(item, point) {
    const margin = 0.015;
    if (item.kind === "icon" || item.kind === "sticky") {
        const bounds = whiteboardItemBounds(item);
        return point.x >= bounds.minX - margin && point.x <= bounds.maxX + margin && point.y >= bounds.minY - margin && point.y <= bounds.maxY + margin;
    }
    if (item.kind === "text") {
        const lines = (item.text || "").split("\n");
        const fontScale = (item.fontSize || 32) / 32;
        const width = Math.min(.45 * fontScale, Math.max(.04, ...lines.map(line => line.length * .021 * fontScale)));
        const height = Math.max(.04 * fontScale, lines.length * .05 * fontScale);
        return point.x >= item.x - margin && point.x <= item.x + width + margin
            && point.y >= item.y - margin && point.y <= item.y + height + margin;
    }
    if (item.kind === "shape") {
        const left = Math.min(item.x, item.x + item.w);
        const right = Math.max(item.x, item.x + item.w);
        const top = Math.min(item.y, item.y + item.h);
        const bottom = Math.max(item.y, item.y + item.h);
        if (point.x < left - margin || point.x > right + margin || point.y < top - margin || point.y > bottom + margin) return false;
        if (["triangle", "diamond", "pentagon", "hexagon", "star"].includes(item.shape)) {
            const vertices = whiteboardPolygonVertices(item);
            return pointInWhiteboardPolygon(point, vertices)
                || vertices.some((start, index) => distanceToSegment(point, start, vertices[(index + 1) % vertices.length]) <= margin);
        }
        if (item.shape === "rectangle") return true;
        if (item.shape === "line" || item.shape === "arrow") {
            return distanceToSegment(point, { x: item.x, y: item.y }, { x: item.x + item.w, y: item.y + item.h }) <= margin;
        }
        if (item.shape === "circle") {
            const rx = Math.max((right - left) / 2, margin);
            const ry = Math.max((bottom - top) / 2, margin);
            const normalized = Math.hypot((point.x - (left + right) / 2) / rx, (point.y - (top + bottom) / 2) / ry);
            return normalized <= 1 + margin / Math.max(rx, ry);
        }
        return false;
    }
    if (item.kind === "pen" && Array.isArray(item.points)) {
        if (item.points.length === 1) return Math.hypot(item.points[0].x - point.x, item.points[0].y - point.y) <= margin * 1.5;
        return item.points.slice(1).some((end, index) => distanceToSegment(point, item.points[index], end) <= margin * 1.5);
    }
    return false;
}

function pointInWhiteboardPolygon(point, vertices) {
    let inside = false;
    for (let i = 0, j = vertices.length - 1; i < vertices.length; j = i++) {
        const a = vertices[i];
        const b = vertices[j];
        const crosses = (a.y > point.y) !== (b.y > point.y)
            && point.x < ((b.x - a.x) * (point.y - a.y)) / (b.y - a.y) + a.x;
        if (crosses) inside = !inside;
    }
    return inside;
}

function whiteboardPolygonVertices(item) {
    const left = Math.min(item.x, item.x + item.w);
    const right = Math.max(item.x, item.x + item.w);
    const top = Math.min(item.y, item.y + item.h);
    const bottom = Math.max(item.y, item.y + item.h);
    const cx = (left + right) / 2;
    const cy = (top + bottom) / 2;
    const rx = (right - left) / 2;
    const ry = (bottom - top) / 2;
    if (item.shape === "rectangle") return [{ x: left, y: top }, { x: right, y: top }, { x: right, y: bottom }, { x: left, y: bottom }];
    if (item.shape === "triangle") return [{ x: cx, y: top }, { x: right, y: bottom }, { x: left, y: bottom }];
    if (item.shape === "diamond") return [{ x: cx, y: top }, { x: right, y: cy }, { x: cx, y: bottom }, { x: left, y: cy }];
    if (item.shape === "pentagon" || item.shape === "hexagon" || item.shape === "star") {
        const count = item.shape === "pentagon" ? 5 : item.shape === "hexagon" ? 6 : 10;
        return Array.from({ length: count }, (_, index) => {
            const angle = -Math.PI / 2 + index * Math.PI * 2 / count;
            const radius = item.shape === "star" && index % 2 === 1 ? .22 : .5;
            return { x: cx + Math.cos(angle) * rx * radius * 2, y: cy + Math.sin(angle) * ry * radius * 2 };
        });
    }
    return [];
}

function normalizedRect(start, end) {
    return { left: Math.min(start.x, end.x), top: Math.min(start.y, end.y), right: Math.max(start.x, end.x), bottom: Math.max(start.y, end.y) };
}

function whiteboardItemBounds(item) {
    if (item.kind === "icon" || item.kind === "sticky") {
        return { minX: item.x, minY: item.y, maxX: Math.min(1, item.x + item.w), maxY: Math.min(1, item.y + item.h) };
    }
    if (item.kind === "shape") {
        return { minX: Math.min(item.x, item.x + item.w), minY: Math.min(item.y, item.y + item.h), maxX: Math.max(item.x, item.x + item.w), maxY: Math.max(item.y, item.y + item.h) };
    }
    if (item.kind === "pen" && item.points?.length) {
        return { minX: Math.min(...item.points.map(point => point.x)), minY: Math.min(...item.points.map(point => point.y)), maxX: Math.max(...item.points.map(point => point.x)), maxY: Math.max(...item.points.map(point => point.y)) };
    }
    const lines = (item.text || "").split("\n");
    const fontScale = (item.fontSize || 32) / 32;
    return { minX: item.x, minY: item.y, maxX: Math.min(1, item.x + Math.min(.45 * fontScale, Math.max(.04, ...lines.map(line => line.length * .021 * fontScale)))), maxY: Math.min(1, item.y + Math.max(.04 * fontScale, lines.length * .05 * fontScale)) };
}

function distanceToSegment(point, start, end) {
    const dx = end.x - start.x;
    const dy = end.y - start.y;
    const lengthSquared = dx * dx + dy * dy;
    const t = lengthSquared ? Math.max(0, Math.min(1, ((point.x - start.x) * dx + (point.y - start.y) * dy) / lengthSquared)) : 0;
    return Math.hypot(point.x - (start.x + t * dx), point.y - (start.y + t * dy));
}

function translateWhiteboardItem(item, original, dx, dy) {
    const points = item.kind === "pen" ? original.points : null;
    const minX = item.kind === "shape" ? Math.min(original.x, original.x + original.w)
        : item.kind === "icon" || item.kind === "sticky" ? original.x
        : item.kind === "pen" ? Math.min(...points.map(point => point.x)) : original.x;
    const maxX = item.kind === "shape" ? Math.max(original.x, original.x + original.w)
        : item.kind === "icon" || item.kind === "sticky" ? original.x + original.w
        : item.kind === "pen" ? Math.max(...points.map(point => point.x)) : Math.min(1, original.x + Math.max(.04, (original.text || "").length * .021 * ((original.fontSize || 32) / 32)));
    const minY = item.kind === "shape" ? Math.min(original.y, original.y + original.h)
        : item.kind === "icon" || item.kind === "sticky" ? original.y
        : item.kind === "pen" ? Math.min(...points.map(point => point.y)) : original.y;
    const maxY = item.kind === "shape" ? Math.max(original.y, original.y + original.h)
        : item.kind === "icon" || item.kind === "sticky" ? original.y + original.h
        : item.kind === "pen" ? Math.max(...points.map(point => point.y)) : Math.min(1, original.y + .05 * (original.text || "").split("\n").length * ((original.fontSize || 32) / 32));
    dx = Math.max(-minX, Math.min(1 - maxX, dx));
    dy = Math.max(-minY, Math.min(1 - maxY, dy));
    if (item.kind === "shape") {
        item.x = original.x + dx;
        item.y = original.y + dy;
    } else if (item.kind === "text" || item.kind === "sticky" || item.kind === "icon") {
        item.x = original.x + dx;
        item.y = original.y + dy;
    } else if (item.kind === "icon" || item.kind === "sticky") {
        item.x = original.x + dx;
        item.y = original.y + dy;
    } else if (item.kind === "pen") {
        item.points = original.points.map(point => ({ x: point.x + dx, y: point.y + dy }));
    }
}

function addWhiteboardItem(item) {
    if (whiteboardState.length >= 300) whiteboardState.shift();
    whiteboardRedoState = [];
    whiteboardPendingDelete = null;
    whiteboardState.push(item);
}

function receiveWhiteboardData(payload, participant, _kind, topic) {
    if (topic !== whiteboardTopic || !participant || (participant.identity !== presenterIdentity && !roomManagerIdentities.has(participant.identity) && !whiteboardEditors.has(participant.identity))) return;
    try {
        const message = JSON.parse(new TextDecoder().decode(payload));
        if (message.type === "snapshot-start") {
            whiteboardState = [];
            whiteboardRedoState = [];
            whiteboardPendingDelete = null;
        }
        else if (message.type === "stroke-start" && message.stroke?.points?.length) {
            addWhiteboardItem({ ...message.stroke, kind: "pen" });
        }
        else if (message.type === "stroke-append" && Array.isArray(message.points)) {
            const stroke = whiteboardState.find(item => item.id === message.id);
            if (stroke) stroke.points.push(...message.points);
        }
        else if (message.type === "stroke" && message.stroke?.points?.length) addWhiteboardItem({ ...message.stroke, kind: "pen" });
        else if (message.type === "item" && message.item) {
            whiteboardPendingDelete = null;
            const index = whiteboardState.findIndex(item => item.id === message.item.id);
            if (index >= 0) whiteboardState[index] = message.item;
            else addWhiteboardItem(message.item);
        }
        else if (message.type === "undo") {
            if (whiteboardPendingDelete?.length) {
                const items = whiteboardPendingDelete;
                whiteboardPendingDelete = null;
                for (const entry of items) {
                    if (!whiteboardState.some(item => item.id === entry.value.id)) whiteboardState.splice(Math.min(entry.index, whiteboardState.length), 0, entry.value);
                }
                whiteboardRedoState = [{ batch: items.map(entry => entry.value) }];
            } else if (whiteboardState.length) {
                const undone = whiteboardState.pop();
                whiteboardSelection.delete(undone.id);
                whiteboardRedoState = [undone];
            }
        }
        else if (message.type === "restore-items" && Array.isArray(message.items)) {
            whiteboardPendingDelete = null;
            for (const item of message.items) {
                if (!whiteboardState.some(candidate => candidate.id === item.id)) whiteboardState.push(item);
            }
            whiteboardRedoState = [{ batch: message.items }];
        }
        else if (message.type === "delete-items" && Array.isArray(message.ids)) {
            const ids = new Set(message.ids);
            whiteboardPendingDelete = whiteboardState.map((value, index) => ({ value, index })).filter(entry => ids.has(entry.value.id));
            whiteboardState = whiteboardState.filter(item => !ids.has(item.id));
            whiteboardSelection = new Set([...whiteboardSelection].filter(id => !ids.has(id)));
            whiteboardRedoState = [];
        }
        else if (message.type === "redo-delete" && Array.isArray(message.ids)) {
            const ids = new Set(message.ids);
            const removed = whiteboardState.map((value, index) => ({ value, index })).filter(entry => ids.has(entry.value.id));
            whiteboardPendingDelete = removed;
            whiteboardState = whiteboardState.filter(item => !ids.has(item.id));
            whiteboardSelection = new Set([...whiteboardSelection].filter(id => !ids.has(id)));
            whiteboardRedoState = [{ batch: removed.map(entry => entry.value) }];
        }
        else if (message.type === "redo" && (message.item || Array.isArray(message.items))) {
            whiteboardPendingDelete = null;
            const items = message.items || [message.item];
            for (const item of items) {
                if (whiteboardState.length >= 300) whiteboardState.shift();
                whiteboardState.push(item);
            }
        }
        else if (message.type === "clear") {
            whiteboardState = [];
            whiteboardRedoState = [];
            whiteboardPendingDelete = null;
            whiteboardSelection.clear();
        }
        drawWhiteboard();
    } catch {
        // Ignore malformed or unsupported whiteboard messages.
    }
}

async function receiveScreenShareData(payload, participant, _kind, topic, _encryptionType, participantIdentity) {
    const senderIdentity = participant?.identity || participantIdentity;
    if (topic !== screenShareTopic || !senderIdentity) return;
    try {
        const message = JSON.parse(new TextDecoder().decode(payload));
        if (message.type === "file-share" && (senderIdentity === presenterIdentity || roomManagerIdentities.has(senderIdentity) || fileShareIdentities.has(senderIdentity))) {
            sharedRoomFile = message;
            dotnet?.invokeMethodAsync("OnRoomFileMessage", message);
        } else if (message.type === "file-share-ended" && (senderIdentity === presenterIdentity || roomManagerIdentities.has(senderIdentity) || fileShareIdentities.has(senderIdentity))) {
            sharedRoomFile = null;
            dotnet?.invokeMethodAsync("OnRoomFileMessage", message);
        } else if ((senderIdentity === presenterIdentity || roomManagerIdentities.has(senderIdentity)) && message.type === "permission-request-ack" && message.requestId) {
            const timer = pendingPermissionRequestTimers.get(message.requestId);
            if (timer) {
                clearTimeout(timer);
                pendingPermissionRequestTimers.delete(message.requestId);
                dotnet?.invokeMethodAsync("OnPermissionRequestDeliveryAcknowledged", message.capability)
                    .catch(error => console.warn("Could not report delivered room permission request", error));
            }
        } else if (isRoomManager() && (message.type === "permission-request" || message.type === "request" || message.type === "speak-request")) {
            const capability = message.capability || (message.type === "speak-request" ? "speak" : "screen-share");
            if (["speak", "screen-share", "whiteboard", "file-share"].includes(capability)) {
                try {
                    await dotnet?.invokeMethodAsync("OnPermissionRequest", senderIdentity, message.name || participant?.name || senderIdentity, capability);
                    if (message.requestId) {
                        await publishRoomControl({ type: "permission-request-ack", requestId: message.requestId, capability }, [senderIdentity]);
                    }
                } catch (error) {
                    console.warn("Could not deliver room permission request to the meeting UI", error);
                }
            }
        } else if ((senderIdentity === presenterIdentity || roomManagerIdentities.has(senderIdentity)) && message.type === "permission-decision") {
            const identity = message.identity || room?.localParticipant.identity;
            if (message.capability === "whiteboard" && identity) {
                if (message.allowed) whiteboardEditors.add(identity);
                else whiteboardEditors.delete(identity);
                if (identity === room?.localParticipant.identity) setupWhiteboard();
            }
            if (message.capability === "file-share" && identity) {
                if (message.allowed) fileShareIdentities.add(identity);
                else fileShareIdentities.delete(identity);
            }
            if (identity !== room?.localParticipant.identity) return;
            if (message.capability === "screen-share") {
                screenShareApproved = !!message.allowed;
                dotnet?.invokeMethodAsync("OnScreenShareDecision", screenShareApproved);
            } else if (message.capability === "speak") {
                dotnet?.invokeMethodAsync("OnSpeakDecision", !!message.allowed);
            } else if (message.capability === "whiteboard") {
                dotnet?.invokeMethodAsync("OnWhiteboardDecision", !!message.allowed);
            } else if (message.capability === "file-share") {
                fileShareApproved = !!message.allowed;
                dotnet?.invokeMethodAsync("OnFileShareDecision", fileShareApproved);
            }
        } else if (senderIdentity === presenterIdentity && message.type === "room-managers") {
            roomManagerIdentities = new Set(Array.isArray(message.identities) ? message.identities : [presenterIdentity]);
        } else if (senderIdentity === presenterIdentity && message.type === "mute-all-notice") {
            dotnet?.invokeMethodAsync("OnMuteAllNotice");
        } else if (senderIdentity === presenterIdentity && message.type === "recording") {
            dotnet?.invokeMethodAsync("OnRecordingStatus", !!message.active);
        }
    } catch {
        // Ignore malformed screen-share request messages.
    }
}

async function publishRoomControl(message, destinationIdentities) {
    if (!room) return false;
    try {
        const bytes = new TextEncoder().encode(JSON.stringify(message));
        await room.localParticipant.publishData(bytes, { reliable: true, topic: screenShareTopic, destinationIdentities });
        return true;
    } catch {
        return false;
    }
}

async function publishWhiteboardMessage(message, destinationIdentities) {
    if (!room || (!isPresenter() && !canEditWhiteboard())) return;
    const bytes = new TextEncoder().encode(JSON.stringify(message));
    try {
        await room.localParticipant.publishData(bytes, { reliable: true, topic: whiteboardTopic, destinationIdentities });
    } catch {
        // LiveKit can reject data while reconnecting; the board remains usable locally.
    }
}

export function connectionState() {
    return room ? room.state : ConnectionState.Disconnected;
}

export function currentParticipants() {
    if (!room) return [];
    return [room.localParticipant, ...room.remoteParticipants.values()].map(participant => ({
        identity: participant.identity,
        name: participant.name || participant.identity,
        isLocal: participant === room.localParticipant,
        isMicrophoneEnabled: isParticipantMicrophoneEnabled(participant)
    }));
}

function isParticipantMicrophoneEnabled(participant) {
    const publication = participant.getTrackPublication(Track.Source.Microphone);
    return publication !== undefined && publication.isMuted === false;
}

export function refreshWhiteboard() {
    if (!whiteboardCanvas || !(whiteboardCanvas instanceof HTMLCanvasElement)) return false;
    setupWhiteboard();
    return true;
}

export function scrollChatToBottom(element) {
    if (element instanceof HTMLElement) element.scrollTop = element.scrollHeight;
}

function state(value) {
    if (dotnet) dotnet.invokeMethodAsync("OnRoomState", value);
}

function screenShareState(on) {
    if (dotnet) dotnet.invokeMethodAsync("OnScreenShare", on);
}

function reportParticipantMicrophones() {
    if (!dotnet || !room) return;
    dotnet.invokeMethodAsync("OnParticipants", currentParticipants());
}

function addTile(track, participant, local = false) {
    if (!tiles) return;
    if (track.sid && tiles.querySelector(`[data-sid="${CSS.escape(track.sid)}"]`)) return;
    if (track.kind === Track.Kind.Audio) {
        if (local) return; // never play our own microphone back
        const audio = track.attach();
        audio.dataset.sid = track.sid;
        tiles?.appendChild(audio);
        return;
    }

    const tile = document.createElement("figure");
    tile.className = "ksc-tile-video";
    tile.dataset.sid = track.sid;
    const video = track.attach();
    video.setAttribute("playsinline", "");
    if (track.source === Track.Source.ScreenShare) {
        video.dataset.trackSource = "screen_share";
        video.addEventListener("loadedmetadata", () => {
            if (video.videoWidth && video.videoHeight) {
                tile.style.aspectRatio = `${video.videoWidth} / ${video.videoHeight}`;
            }
        }, { once: true });
    } else if (track.source === Track.Source.Camera) {
        video.dataset.trackSource = "camera";
    }
    if (local) video.muted = true;
    const caption = document.createElement("figcaption");
    caption.textContent = (participant && (participant.name || participant.identity)) || "";
    tile.append(video, caption);
    const enlarge = document.createElement("button");
    enlarge.type = "button";
    enlarge.className = "ksc-tile-expand";
    enlarge.textContent = "بزرگ‌نمایی";
    enlarge.setAttribute("aria-label", `بزرگ‌نمایی تصویر ${(participant && (participant.name || participant.identity)) || "شرکت‌کننده"}`);
    enlarge.setAttribute("aria-pressed", "false");
    enlarge.addEventListener("click", async () => {
        if (tiles?.classList.contains("ksc-room-grid-single")) {
            try {
                if (document.fullscreenElement === tile) await document.exitFullscreen();
                else if (tile.classList.contains("ksc-tile-expanded")) tile.classList.remove("ksc-tile-expanded");
                else await tile.requestFullscreen();
            } catch {
                tile.classList.toggle("ksc-tile-expanded");
            }
            const isExpanded = document.fullscreenElement === tile || tile.classList.contains("ksc-tile-expanded");
            enlarge.textContent = isExpanded ? "بازگشت" : "بزرگ‌نمایی";
            enlarge.setAttribute("aria-pressed", String(isExpanded));
            return;
        }

        if (expandedTile && expandedTile !== tile) {
            expandedTile.classList.remove("ksc-tile-expanded");
            const previousButton = expandedTile.querySelector(".ksc-tile-expand");
            if (previousButton) {
                previousButton.textContent = "بزرگ‌نمایی";
                previousButton.setAttribute("aria-pressed", "false");
            }
        }

        const shouldExpand = !tile.classList.contains("ksc-tile-expanded");
        tile.classList.toggle("ksc-tile-expanded", shouldExpand);
        expandedTile = shouldExpand ? tile : null;
        enlarge.textContent = shouldExpand ? "بازگشت" : "بزرگ‌نمایی";
        enlarge.setAttribute("aria-pressed", String(shouldExpand));
    });
    tile.appendChild(enlarge);
    if (track.source === Track.Source.ScreenShare) {
        const expand = document.createElement("button");
        expand.type = "button";
        expand.className = "ksc-screen-share-expand";
        expand.textContent = "تمام‌صفحه";
        expand.setAttribute("aria-label", "نمایش اشتراک صفحه به‌صورت تمام‌صفحه");
        expand.addEventListener("click", async () => {
            try {
                if (document.fullscreenElement === tile) await document.exitFullscreen();
                else await tile.requestFullscreen();
            } catch {
                // Fullscreen can be unavailable in embedded or restricted browsers.
            }
        });
        tile.appendChild(expand);
    }
    tiles.appendChild(tile);
    syncMediaEmptyState();
}

function removeTile(sid) {
    if (!sid) return;
    tiles?.querySelectorAll(`[data-sid="${CSS.escape(sid)}"]`).forEach(el => {
        if (expandedTile === el) expandedTile = null;
        el.remove();
    });
    syncMediaEmptyState();
}

function syncMediaEmptyState() {
    if (!tiles) return;
    const empty = tiles.querySelector(".ksc-room-empty");
    const tileCount = tiles.querySelectorAll(".ksc-tile-video").length;
    if (empty) empty.hidden = tileCount > 0;
    tiles.classList.toggle("ksc-room-grid-single", tileCount === 1);
}
