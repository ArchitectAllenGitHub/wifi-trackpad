"use strict";

const pairing = document.querySelector("#pairing");
const code = document.querySelector("#code");
const pairButton = pairing.querySelector("button");
const pairingError = document.querySelector("#pairing-error");
const status = document.querySelector("#status");
const setup = document.querySelector("main");
const pad = document.querySelector("#pad");
const wakePanel = document.querySelector("#wake-panel");
const wakeStatus = document.querySelector("#wake-status");
const wakeRetry = document.querySelector("#wake-retry");
const rotatedPad = window.matchMedia("(orientation: portrait) and (pointer: coarse)");

const reconnectDelay = 1500;
const maxMovement = 120;
const scrollPixels = 32;
const tapTolerance = 8;
const tapDuration = 260;
const doubleTapInterval = 280;
const doubleTapDistance = 32;
const dragStart = "drag start";
const dragEnd = "drag end";
const scrollGrace = 80;
const swipeDistance = 42;
const swipeAxisRatio = 1.25;
const movementScale = 1.65;
const wakeNoticeDuration = 2400;

let socket;
let wakeLock;
let requestingWakeLock = false;
let wakeNoticeTimer;
let retryWakeOnTouch = false;
let pageActive = true;
let connecting = false;
let retryTimer;
let frame;
let pendingX = 0;
let pendingY = 0;
let pendingScroll = 0;
let gesture;
let pendingTap;
let tapTimer;
const fingers = new Map();

function showStatus(message, connected = false) {
    status.textContent = message;
    setup.hidden = connected;
    pad.hidden = !connected;
}

function retry() {
    clearTimeout(retryTimer);
    retryTimer = setTimeout(connect, reconnectDelay);
}

function showWakeStatus(message, canRetry = false, autoHide = false) {
    clearTimeout(wakeNoticeTimer);
    wakeStatus.textContent = message;
    wakeRetry.hidden = !canRetry;
    wakePanel.hidden = !message;
    if (autoHide)
        wakeNoticeTimer = setTimeout(() => showWakeStatus(""), wakeNoticeDuration);
}

function releaseWakeLock() {
    const activeLock = wakeLock;
    wakeLock = undefined;
    retryWakeOnTouch = false;
    showWakeStatus("");
    if (activeLock && !activeLock.released)
        activeLock.release().catch(() => {});
}

async function keepScreenAwake() {
    if (!pageActive || document.hidden || socket?.readyState !== WebSocket.OPEN ||
        requestingWakeLock || (wakeLock && !wakeLock.released))
        return;

    if (!window.isSecureContext || !navigator.wakeLock) {
        retryWakeOnTouch = false;
        showWakeStatus(window.isSecureContext ? "当前浏览器不支持常亮" : "常亮需要受信任的 HTTPS");
        return;
    }

    const connectedSocket = socket;
    requestingWakeLock = true;
    try {
        const acquiredLock = await navigator.wakeLock.request("screen");
        if (!pageActive || document.hidden || socket !== connectedSocket || socket.readyState !== WebSocket.OPEN) {
            await acquiredLock.release();
            return;
        }
        if (acquiredLock.released) {
            showWakeStatus("系统已释放常亮", true);
            return;
        }
        wakeLock = acquiredLock;
        retryWakeOnTouch = false;
        showWakeStatus("常亮已开启", false, true);
        acquiredLock.addEventListener("release", () => {
            if (wakeLock !== acquiredLock)
                return;
            wakeLock = undefined;
            if (pageActive && !document.hidden && socket === connectedSocket) {
                retryWakeOnTouch = true;
                showWakeStatus("系统已释放常亮", true);
            }
        });
    } catch {
        if (pageActive && !document.hidden && socket === connectedSocket)
            showWakeStatus("系统未授予常亮", true);
    } finally {
        requestingWakeLock = false;
        if (socket !== connectedSocket)
            void keepScreenAwake();
    }
}

wakeRetry.addEventListener("click", () => {
    retryWakeOnTouch = false;
    void keepScreenAwake();
});

async function connect() {
    if (connecting || socket || document.hidden)
        return;

    clearTimeout(retryTimer);
    connecting = true;
    try {
        const session = await fetch("/session", { cache: "no-store" });
        if (session.status === 401) {
            pairing.hidden = false;
            showStatus("等待配对");
            return;
        }
        if (!session.ok)
            throw new Error("连接失败");
        if (document.hidden)
            return;

        pairing.hidden = true;
        const address = new URL("/input", location.href);
        address.protocol = location.protocol === "https:" ? "wss:" : "ws:";
        socket = new WebSocket(address);
        socket.addEventListener("open", () => {
            showStatus("已连接", true);
            retryWakeOnTouch = true;
            void keepScreenAwake();
        });
        socket.addEventListener("close", () => {
            socket = undefined;
            releaseWakeLock();
            clearGestures();
            showStatus("连接中断，正在重连");
            retry();
        });
    } catch {
        showStatus("正在尝试连接 Windows");
        retry();
    } finally {
        connecting = false;
    }
}

pairing.addEventListener("submit", async event => {
    event.preventDefault();
    pairButton.disabled = true;
    pairingError.textContent = "";
    try {
        const response = await fetch("/pair", { method: "POST", body: code.value.trim() });
        if (!response.ok) {
            pairingError.textContent = response.status === 429
                ? "尝试次数过多，请稍后重试。"
                : "配对失败，请核对 Windows 窗口里的配对码。";
            return;
        }
        code.value = "";
        showStatus("正在连接");
        await connect();
    } catch {
        pairingError.textContent = "无法连接到 Windows，请检查 Wi-Fi。";
    } finally {
        pairButton.disabled = false;
    }
});

function send(message) {
    if (socket?.readyState !== WebSocket.OPEN ||
        (socket.bufferedAmount >= 4096 && message !== dragEnd))
        return false;
    socket.send(message);
    return true;
}

function discardTap() {
    clearTimeout(tapTimer);
    pendingTap = undefined;
}

function commitTap() {
    if (!pendingTap)
        return;
    discardTap();
    send("left");
}

function endDrag(flushMovement = false) {
    if (!gesture?.dragging)
        return;

    cancelAnimationFrame(frame);
    frame = undefined;
    if (flushMovement)
        flush();
    send(dragEnd);
    gesture.dragging = false;
    pendingX = 0;
    pendingY = 0;
}

function clearGestures() {
    endDrag();
    discardTap();
    fingers.clear();
    gesture = undefined;
    pendingX = 0;
    pendingY = 0;
    pendingScroll = 0;
    cancelAnimationFrame(frame);
    frame = undefined;
}

function flush() {
    frame = undefined;
    const x = Math.max(-maxMovement, Math.min(maxMovement, Math.trunc(pendingX)));
    const y = Math.max(-maxMovement, Math.min(maxMovement, Math.trunc(pendingY)));
    pendingX %= 1;
    pendingY %= 1;
    if (x || y)
        send(`move ${x} ${y}`);

    const steps = Math.trunc(pendingScroll / scrollPixels);
    if (steps && gesture?.count === 2 && !gesture.ended &&
        performance.now() - gesture.countChangedAt < scrollGrace) {
        frame = requestAnimationFrame(flush);
        return;
    }
    for (let i = 0; i < Math.min(4, Math.abs(steps)); i++)
        send(steps > 0 ? "scroll up" : "scroll down");
    pendingScroll %= scrollPixels;
}

function padPosition(event) {
    // 竖排锁定时把触摸区顺时针旋转，输入用逆变换回到横向坐标。
    return rotatedPad.matches
        ? { x: event.clientY, y: -event.clientX }
        : { x: event.clientX, y: event.clientY };
}

function updateFinger(finger, event) {
    const { x, y } = padPosition(event);
    finger.x = x;
    finger.y = y;
    if (Math.hypot(finger.x - finger.downX, finger.y - finger.downY) >= tapTolerance)
        gesture.tap = false;
}

function swipeDirection() {
    let x = 0;
    let y = 0;
    for (const finger of fingers.values()) {
        x += finger.x - finger.startX;
        y += finger.y - finger.startY;
    }
    const distanceX = Math.abs(x);
    const distanceY = Math.abs(y);
    const required = swipeDistance * gesture.count;
    if (distanceX >= required && distanceX >= distanceY * swipeAxisRatio)
        return x > 0 ? "right" : "left";
    if (distanceY >= required && distanceY >= distanceX * swipeAxisRatio)
        return y > 0 ? "down" : "up";
}

pad.addEventListener("pointerdown", event => {
    if (event.target === wakeRetry || event.button !== 0 || socket?.readyState !== WebSocket.OPEN)
        return;

    const now = performance.now();
    const { x, y } = padPosition(event);
    if (fingers.size === 0) {
        const dragCandidate = pendingTap && now - pendingTap.time < doubleTapInterval &&
            Math.hypot(x - pendingTap.x, y - pendingTap.y) < doubleTapDistance;
        if (dragCandidate)
            clearTimeout(tapTimer);
        else
            commitTap();
        gesture = { count: 0, startedAt: now, tap: true, ended: false, cancelled: false, dragCandidate };
    } else {
        if (gesture.dragCandidate) {
            gesture.dragCandidate = false;
            commitTap();
        }
        if (gesture.dragging || gesture.ended) {
            endDrag();
            gesture.cancelled = true;
        }
    }

    fingers.set(event.pointerId, { x, y, downX: x, downY: y, startX: x, startY: y });
    if (!gesture.ended) {
        gesture.count = fingers.size;
        gesture.countChangedAt = now;
        pendingScroll = 0;
        if (gesture.count > 1) {
            pendingX = 0;
            pendingY = 0;
        }
        for (const finger of fingers.values()) {
            finger.startX = finger.x;
            finger.startY = finger.y;
        }
    }
    pad.setPointerCapture(event.pointerId);
});

function movePointer(event) {
    const finger = fingers.get(event.pointerId);
    if (!finger || gesture.cancelled)
        return;

    const x = finger.x;
    const y = finger.y;
    const wasTap = gesture.tap;
    updateFinger(finger, event);
    if (gesture.ended)
        return;

    if (gesture.count === 1 && !gesture.tap) {
        if (gesture.dragCandidate) {
            gesture.dragCandidate = false;
            if (send(dragStart)) {
                discardTap();
                gesture.dragging = true;
            } else {
                commitTap();
            }
        }
        pendingX += (finger.x - (wasTap ? finger.startX : x)) * movementScale;
        pendingY += (finger.y - (wasTap ? finger.startY : y)) * movementScale;
    } else if (gesture.count === 2) {
        pendingScroll += (finger.y - y) / 2;
    } else {
        return;
    }

    frame ??= requestAnimationFrame(flush);
}

pad.addEventListener("pointermove", movePointer);

function endPointer(event) {
    const finger = fingers.get(event.pointerId);
    if (!finger)
        return;

    if (event.type === "pointerup") {
        if (gesture.dragging) {
            movePointer(event);
            endDrag(true);
        }
        updateFinger(finger, event);
        if (!gesture.ended && (gesture.count === 3 || gesture.count === 4))
            gesture.swipe = swipeDirection();
    } else {
        endDrag();
        if (gesture.dragCandidate)
            discardTap();
        gesture.cancelled = true;
        pendingX = 0;
        pendingY = 0;
        pendingScroll = 0;
    }

    // 第一次抬手确定手势，剩余手指的移动不能变成鼠标移动或滚动。
    gesture.ended = true;
    fingers.delete(event.pointerId);
    if (fingers.size)
        return;

    if (!gesture.cancelled) {
        const isTap = gesture.tap && performance.now() - gesture.startedAt < tapDuration;
        if (isTap && gesture.count === 1) {
            if (gesture.dragCandidate) {
                commitTap();
                send("left");
            } else {
                // 等待第二次触碰，避免拖选前先向 Windows 提交单击。
                pendingTap = { x: finger.x, y: finger.y, time: performance.now() };
                tapTimer = setTimeout(commitTap, doubleTapInterval);
            }
        } else if (isTap && gesture.count === 2) {
            send("right");
        } else if (gesture.count === 3 || gesture.count === 4) {
            const action = gesture.swipe ?? (isTap ? "tap" : undefined);
            if (action)
                send(`gesture ${gesture.count} ${action}`);
        } else if (gesture.dragCandidate) {
            commitTap();
        }
    }
    gesture = undefined;
}

for (const type of ["pointerup", "pointercancel", "lostpointercapture"])
    pad.addEventListener(type, endPointer);
pad.addEventListener("pointerup", event => {
    if (event.target !== wakeRetry && retryWakeOnTouch && !requestingWakeLock) {
        retryWakeOnTouch = false;
        void keepScreenAwake();
    }
});
pad.addEventListener("contextmenu", event => event.preventDefault());
window.addEventListener("pagehide", () => {
    pageActive = false;
    releaseWakeLock();
    clearGestures();
});
window.addEventListener("pageshow", () => {
    pageActive = true;
    void connect();
    void keepScreenAwake();
});
rotatedPad.addEventListener("change", clearGestures);
document.addEventListener("visibilitychange", () => {
    if (document.hidden) {
        releaseWakeLock();
        clearGestures();
    } else {
        retryWakeOnTouch = true;
        void connect();
        void keepScreenAwake();
    }
});

connect();
