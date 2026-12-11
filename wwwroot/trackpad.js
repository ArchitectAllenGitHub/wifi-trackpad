"use strict";

const pairing = document.querySelector("#pairing");
const code = document.querySelector("#code");
const codeLabel = document.querySelector("#code-label");
const pairButton = pairing.querySelector('button[type="submit"]');
const pairingError = document.querySelector("#pairing-error");
const bluetoothPairAgain = document.querySelector("#bluetooth-pair-again");
const status = document.querySelector("#status");
const setup = document.querySelector("main");
const pad = document.querySelector("#pad");
const wakePanel = document.querySelector("#wake-panel");
const wakeStatus = document.querySelector("#wake-status");
const wakeRetry = document.querySelector("#wake-retry");
const rotatedPad = window.matchMedia("(orientation: portrait) and (pointer: coarse)");
const transportSwitch = document.querySelector("#transport-switch");
const bluetoothPath = "/ble";
const bluetoothMode = location.pathname.replace(/\/$/, "") === bluetoothPath ||
    new URLSearchParams(location.search).get("mode") === "ble";
const bluetoothNeedsSafari = bluetoothMode && navigator.standalone === true && !navigator.bluetooth;

const reconnectDelay = 1500;
const maxBluetoothRetryDelay = 15000;
const phoneCredentialTimeout = 4000;
const maxMovement = 120;
const tapTolerance = 8;
const tapDuration = 260;
const doubleTapInterval = 280;
const doubleTapDistance = 32;
const dragStart = "drag start";
const dragEnd = "drag end";
const touchpadGrace = 80;
const touchpadWidth = 10000;
const touchpadHeight = 6000;
const swipeDistance = 42;
const swipeAxisRatio = 1.25;
const windowSwitchHeartbeat = 2000;
const maxWindowStepsPerFrame = 4;
const movementScale = 1.65;
const wakeNoticeDuration = 2400;

let socket;
let bluetooth;
let connectingBluetooth = false;
let pairingBluetoothAgain = false;
let bluetoothRetryTimer;
let bluetoothRetryDelay = reconnectDelay;
let bluetoothReady = false;
let phoneCredential;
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
let gesture;
let pendingTap;
let tapTimer;
let windowSwitchTimer;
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

function currentConnection() {
    if (bluetoothMode)
        return bluetooth?.connected ? bluetooth : undefined;
    return socket?.readyState === WebSocket.OPEN ? socket : undefined;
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
    if (!pageActive || document.hidden || !currentConnection() ||
        requestingWakeLock || (wakeLock && !wakeLock.released))
        return;

    if (!window.isSecureContext || !navigator.wakeLock) {
        retryWakeOnTouch = false;
        showWakeStatus(window.isSecureContext ? "当前浏览器不支持常亮" : "常亮需要受信任的 HTTPS");
        return;
    }

    const connection = currentConnection();
    requestingWakeLock = true;
    try {
        const acquiredLock = await navigator.wakeLock.request("screen");
        if (!pageActive || document.hidden || currentConnection() !== connection) {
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
            if (pageActive && !document.hidden && currentConnection() === connection) {
                retryWakeOnTouch = true;
                showWakeStatus("系统已释放常亮", true);
            }
        });
    } catch {
        if (pageActive && !document.hidden && currentConnection() === connection)
            showWakeStatus("系统未授予常亮", true);
    } finally {
        requestingWakeLock = false;
        if (currentConnection() !== connection)
            void keepScreenAwake();
    }
}

wakeRetry.addEventListener("click", () => {
    retryWakeOnTouch = false;
    void keepScreenAwake();
});

async function connect() {
    if (bluetoothMode || connecting || socket || document.hidden)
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

function showBluetoothForm(message) {
    const saved = bluetoothPairing();
    const remembered = Boolean(saved);
    code.hidden = remembered;
    code.disabled = remembered;
    code.required = !remembered;
    codeLabel.hidden = remembered;
    bluetoothPairAgain.hidden = !remembered;
    pairButton.textContent = remembered ? "连接蓝牙" : "搜索并连接蓝牙";
    pairing.hidden = false;
    showStatus(message ?? (saved?.phone ? "已识别手机证书"
        : remembered ? "已保存蓝牙配对" : "等待蓝牙配对"));
}

function bluetoothPairing() {
    if (pairingBluetoothAgain)
        return undefined;
    const saved = BluetoothInput.rememberedDevice();
    return phoneCredential ? { id: saved?.id, credential: phoneCredential, phone: true } : saved;
}

async function initializeBluetooth() {
    if (navigator.onLine !== false) {
        showStatus("正在检查手机证书");
        try {
            const response = await fetch("/ble-credential", {
                method: "POST",
                cache: "no-store",
                signal: AbortSignal.timeout(phoneCredentialTimeout)
            });
            if (response.ok) {
                const credential = await response.text();
                if (BluetoothInput.phoneSecretPattern.test(credential))
                    phoneCredential = credential;
            }
        } catch {
            // 离线时继续使用本地保存的配对。
        }
    }
    bluetoothReady = true;
    showBluetoothForm();
    void connectBluetooth(true);
}

function retryBluetooth() {
    clearTimeout(bluetoothRetryTimer);
    if (!pageActive || document.hidden || !bluetoothPairing()?.id ||
        !BluetoothInput.canReconnect())
        return;

    bluetoothRetryTimer = setTimeout(() => void connectBluetooth(true), bluetoothRetryDelay);
    bluetoothRetryDelay = Math.min(bluetoothRetryDelay * 2, maxBluetoothRetryDelay);
}

async function connectBluetooth(automatic = false) {
    if (!bluetoothMode || !bluetoothReady || bluetoothNeedsSafari || connectingBluetooth || bluetooth?.connected ||
        !pageActive || document.hidden)
        return;

    const saved = bluetoothPairing();
    if (automatic && (!saved?.id || !BluetoothInput.canReconnect()))
        return;

    if (!automatic && typeof navigator.bluetooth?.requestDevice !== "function") {
        pairingError.textContent = "当前页面无法搜索蓝牙。请在 iPhone 设置中允许 Bluefy 使用蓝牙，或在 Safari 启用 beacio 并允许当前 HTTPS 网站。";
        return;
    }

    clearTimeout(bluetoothRetryTimer);
    connectingBluetooth = true;
    pairButton.disabled = true;
    bluetoothPairAgain.disabled = true;
    pairingError.textContent = "";
    if (automatic)
        showStatus("正在恢复蓝牙连接");
    let retryAutomatically = false;
    try {
        const connection = await BluetoothInput.connect({ code: saved ? "" : code.value.trim(), saved, automatic }, disconnected => {
            if (bluetooth !== disconnected)
                return;
            bluetooth = undefined;
            releaseWakeLock();
            clearGestures();
            showBluetoothForm("蓝牙已断开");
            retryBluetooth();
        });
        if (!connection?.connected) {
            if (automatic) {
                showBluetoothForm("已记住配对，可点「连接蓝牙」");
                retryAutomatically = true;
            }
            return;
        }
        if (!pageActive || document.hidden) {
            connection.close();
            return;
        }

        bluetooth = connection;
        bluetoothRetryDelay = reconnectDelay;
        pairingBluetoothAgain = false;
        code.value = "";
        pairing.hidden = true;
        showStatus("蓝牙已连接", true);
        retryWakeOnTouch = true;
        void keepScreenAwake();
    } catch (error) {
        if (automatic) {
            showBluetoothForm("等待电脑蓝牙，正在重试");
            retryAutomatically = true;
        } else {
            if (error?.name === "NotFoundError")
                pairingError.textContent = "未选择触摸板，请确认 Windows 已显示正在广播。";
            else if (saved?.phone)
                pairingError.textContent = "未能验证此电脑，请确认选中了当前地址对应的 Windows 电脑，并已重启接收程序。";
            else if (saved)
                pairingError.textContent = "未能恢复蓝牙配对。请选择原来的电脑，或点「重新配对」。";
            else
                pairingError.textContent = "蓝牙连接或配对失败，请检查系统蓝牙与 Windows 窗口里的配对码。";
        }
    } finally {
        connectingBluetooth = false;
        pairButton.disabled = false;
        bluetoothPairAgain.disabled = false;
        if (retryAutomatically)
            retryBluetooth();
    }
}

bluetoothPairAgain.addEventListener("click", () => {
    clearTimeout(bluetoothRetryTimer);
    pairingBluetoothAgain = true;
    pairingError.textContent = "";
    showBluetoothForm();
    code.focus();
});

pairing.addEventListener("submit", async event => {
    event.preventDefault();
    if (bluetoothMode) {
        await connectBluetooth();
        return;
    }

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
    if (bluetoothMode)
        return bluetooth?.send(message) ?? false;
    if (socket?.readyState !== WebSocket.OPEN ||
        (socket.bufferedAmount >= 4096 && message !== dragEnd &&
            message !== touchpadCommands.end && message !== touchpadCommands.cancel &&
            message !== windowSwitchCommands.end && message !== windowSwitchCommands.cancel))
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
    endTouchpad(touchpadCommands.cancel);
    endWindowSwitch(windowSwitchCommands.cancel);
    discardTap();
    fingers.clear();
    gesture = undefined;
    pendingX = 0;
    pendingY = 0;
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

    if ((gesture?.count === 2 || gesture?.count === 3) && !gesture.tap && !gesture.ended && !gesture.cancelled) {
        if (performance.now() - gesture.countChangedAt < touchpadGrace)
            frame = requestAnimationFrame(flush);
        else if (gesture.count === 2)
            sendTouchpadFrame();
        else
            updateWindowSwitch(swipeOffset());
    }
}

function touchpadGeometry() {
    const bounds = pad.getBoundingClientRect();
    const rotated = rotatedPad.matches;
    const width = rotated ? bounds.height : bounds.width;
    const height = rotated ? bounds.width : bounds.height;
    const scale = Math.min(touchpadWidth / width, touchpadHeight / height);
    // 两轴用同一个比例，保留两指的真实距离变化。
    return {
        scale,
        x: (rotated ? bounds.top : bounds.left) - (touchpadWidth / scale - width) / 2,
        y: (rotated ? -bounds.right : bounds.top) - (touchpadHeight / scale - height) / 2
    };
}

function touchpadFrame(start) {
    const { scale, x, y } = gesture.touchpadGeometry;
    const encode = (value, limit) => Math.max(0, Math.min(limit, Math.round(value * scale)))
        .toString(16).padStart(4, "0");
    let coordinates = "";
    for (const finger of fingers.values()) {
        coordinates += encode((start ? finger.startX : finger.x) - x, touchpadWidth);
        coordinates += encode((start ? finger.startY : finger.y) - y, touchpadHeight);
    }
    return coordinates;
}

function sendTouchpadFrame() {
    if (!gesture.touchpadFrame) {
        const start = touchpadFrame(true);
        if (!send(`${touchpadCommands.start} ${start}`))
            return;
        gesture.touchpadFrame = start;
    }
    const latest = touchpadFrame(false);
    if (latest !== gesture.touchpadFrame && send(`${touchpadCommands.move} ${latest}`))
        gesture.touchpadFrame = latest;
}

function endTouchpad(command) {
    if (gesture?.touchpadFrame) {
        send(command);
        gesture.touchpadFrame = undefined;
    }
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

function swipeOffset() {
    let x = 0;
    let y = 0;
    for (const finger of fingers.values()) {
        x += finger.x - finger.startX;
        y += finger.y - finger.startY;
    }
    return { x: x / gesture.count, y: y / gesture.count };
}

function swipeDirection({ x, y }) {
    const distanceX = Math.abs(x);
    const distanceY = Math.abs(y);
    if (distanceX >= swipeDistance && distanceX >= distanceY * swipeAxisRatio)
        return x > 0 ? "right" : "left";
    if (distanceY >= swipeDistance && distanceY >= distanceX * swipeAxisRatio)
        return y > 0 ? "down" : "up";
}

function updateWindowSwitch(offset) {
    if (gesture.windowSwitchOffset === undefined) {
        const direction = swipeDirection(offset);
        if (direction !== "left" && direction !== "right")
            return;
        if (!send(windowSwitchCommands[direction]))
            return;

        gesture.windowSwitchOffset = offset;
        windowSwitchTimer = setInterval(() => send(windowSwitchCommands.hold), windowSwitchHeartbeat);
        return;
    }

    const anchor = gesture.windowSwitchOffset;
    for (let step = 0; step < maxWindowStepsPerFrame; step++) {
        const dx = offset.x - anchor.x;
        const dy = offset.y - anchor.y;
        const horizontal = Math.abs(dx) >= Math.abs(dy);
        const delta = horizontal ? dx : dy;
        if (Math.abs(delta) < swipeDistance)
            break;
        const direction = horizontal ? (delta < 0 ? "left" : "right") : (delta < 0 ? "up" : "down");
        if (!send(windowSwitchCommands[direction]))
            break;
        // 每步只走主方向。同一次斜滑的横向和纵向不会先后各选一次。
        anchor.x = horizontal ? anchor.x + Math.sign(dx) * swipeDistance : offset.x;
        anchor.y = horizontal ? offset.y : anchor.y + Math.sign(dy) * swipeDistance;
    }
}

function endWindowSwitch(command) {
    if (gesture?.windowSwitchOffset === undefined)
        return;
    clearInterval(windowSwitchTimer);
    send(command);
    gesture.windowSwitchOffset = undefined;
}

pad.addEventListener("pointerdown", event => {
    if (event.target === wakeRetry || event.button !== 0 || !currentConnection())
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
        endTouchpad(touchpadCommands.cancel);
        endWindowSwitch(windowSwitchCommands.cancel);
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
        if (gesture.count === 2)
            gesture.touchpadGeometry = touchpadGeometry();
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
    } else if ((gesture.count !== 2 && gesture.count !== 3) || gesture.tap) {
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
        if (!gesture.ended && !gesture.cancelled && gesture.count === 2 && !gesture.tap) {
            sendTouchpadFrame();
            endTouchpad(touchpadCommands.end);
        }
        if (!gesture.ended && !gesture.cancelled && (gesture.count === 3 || gesture.count === 4)) {
            const offset = swipeOffset();
            if (gesture.count === 3)
                updateWindowSwitch(offset);
            gesture.swipe = swipeDirection(offset);
        }
    } else {
        endDrag();
        endTouchpad(touchpadCommands.cancel);
        endWindowSwitch(windowSwitchCommands.cancel);
        if (gesture.dragCandidate)
            discardTap();
        gesture.cancelled = true;
        pendingX = 0;
        pendingY = 0;
    }

    // 第一次抬手确定手势，剩余手指的移动不能变成鼠标移动或滚动。
    gesture.ended = true;
    fingers.delete(event.pointerId);
    if (fingers.size)
        return;

    if (gesture.windowSwitchOffset !== undefined) {
        endWindowSwitch(windowSwitchCommands.end);
    } else if (!gesture.cancelled) {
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
    clearTimeout(bluetoothRetryTimer);
    releaseWakeLock();
    clearGestures();
    bluetooth?.close();
});
window.addEventListener("pageshow", () => {
    pageActive = true;
    bluetoothRetryDelay = reconnectDelay;
    void connect();
    void connectBluetooth(true);
    void keepScreenAwake();
});
if (typeof rotatedPad.addEventListener === "function")
    rotatedPad.addEventListener("change", clearGestures);
else
    rotatedPad.addListener?.(clearGestures);
document.addEventListener("visibilitychange", () => {
    if (document.hidden) {
        clearTimeout(bluetoothRetryTimer);
        releaseWakeLock();
        clearGestures();
        bluetooth?.close();
    } else {
        bluetoothRetryDelay = reconnectDelay;
        retryWakeOnTouch = true;
        void connect();
        void connectBluetooth(true);
        void keepScreenAwake();
    }
});

if (bluetoothMode) {
    transportSwitch.href = "/";
    transportSwitch.textContent = "切换到 Wi-Fi";
    if (bluetoothNeedsSafari) {
        document.querySelector("#ble-browser-address").textContent = new URL(bluetoothPath, location.href).href;
        document.querySelector("#ble-browser-help").hidden = false;
        showStatus("请用 Safari 打开");
    } else {
        document.querySelector("#bluetooth-toolbar-hint").hidden = false;
        void initializeBluetooth();
    }
} else {
    void connect();
}

if (window.isSecureContext && "serviceWorker" in navigator) {
    const registration = navigator.serviceWorker.register("/trackpad-sw.js");
    if (bluetoothMode && !bluetoothNeedsSafari) {
        const offlineStatus = document.querySelector("#offline-status");
        const showCacheStatus = async () => {
            const cached = "caches" in window && await caches.match(bluetoothPath);
            offlineStatus.textContent = cached
                ? "蓝牙入口已缓存，可离线打开。"
                : "蓝牙入口尚未缓存，离线前请先在当前浏览器打开蓝牙入口。";
            offlineStatus.hidden = false;
        };
        const showCacheError = () => {
            offlineStatus.textContent = "网页未能缓存，重新打开时可能需要联网。";
            offlineStatus.hidden = false;
        };
        navigator.serviceWorker.addEventListener("controllerchange", () => {
            void showCacheStatus().catch(showCacheError);
        });
        registration.then(() => navigator.serviceWorker.ready).then(showCacheStatus).catch(showCacheError);
    } else {
        registration.catch(() => {});
    }
}
