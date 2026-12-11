"use strict";

const touchpadCommands = Object.freeze({ start: "ts", move: "tm", end: "te", cancel: "tc" });
const windowSwitchCommands = Object.freeze({
    left: "window left", right: "window right", up: "window up", down: "window down",
    end: "window end", cancel: "window cancel", hold: "window hold"
});

class BluetoothInput {
    static serviceId = "49cb58e0-f7a1-44ed-83b8-4a836bfed8b2";
    static inputId = "49cb58e1-f7a1-44ed-83b8-4a836bfed8b2";
    static challengeId = "49cb58e2-f7a1-44ed-83b8-4a836bfed8b2";
    static heartbeatInterval = 2000;
    static autoConnectTimeout = 10000;
    static maxQueueLength = 24;
    static maxMovement = 120;
    static dragStart = "drag start";
    static dragRelease = "drag end";
    static rememberDevice = 1;
    static resumeDevice = 2;
    static provePhone = 3;
    static proofLength = 16;
    static phoneSecretPattern = /^[0-9a-f]{64}$/;
    static credentialKey = "wifi-trackpad-ble-device";
    static lastAuthorizedDevice;

    static rememberedDevice() {
        try {
            const saved = JSON.parse(localStorage.getItem(BluetoothInput.credentialKey));
            if (typeof saved?.id === "string" && saved.id && typeof saved.credential === "string" &&
                (saved.phone === true ? BluetoothInput.phoneSecretPattern : /^[0-9a-f]{32}$/).test(saved.credential))
                return saved;
        } catch {
            // Safari 的网站存储可能不可用。
        }
    }

    static canReconnect() {
        return Boolean(BluetoothInput.lastAuthorizedDevice) ||
            typeof navigator.bluetooth?.getDevices === "function";
    }

    static async connect(options, onDisconnect) {
        if (!options.automatic)
            return BluetoothInput.open(options, onDisconnect);

        const controller = new AbortController();
        const { signal } = controller;
        const timeout = setTimeout(() => controller.abort(), BluetoothInput.autoConnectTimeout);
        const cancelled = new Promise((_, reject) => {
            signal.addEventListener("abort", () => reject(signal.reason), { once: true });
        });
        try {
            return await Promise.race([BluetoothInput.open({ ...options, signal }, onDisconnect), cancelled]);
        } finally {
            clearTimeout(timeout);
        }
    }

    static async open({ code, saved, automatic, signal }, onDisconnect) {
        const lastDevice = BluetoothInput.lastAuthorizedDevice;
        const device = automatic
            ? (lastDevice?.id === saved.id ? lastDevice
                : (await navigator.bluetooth.getDevices?.())?.find(device => device.id === saved.id))
            : await navigator.bluetooth.requestDevice({ filters: [{ services: [BluetoothInput.serviceId] }] });
        signal?.throwIfAborted();
        if (!device)
            return undefined;
        if (saved?.id && device.id !== saved.id && !saved.phone)
            throw new Error("BluetoothDeviceChanged");
        BluetoothInput.lastAuthorizedDevice = device;

        const encoder = new TextEncoder();
        const cancelConnect = () => {
            try { device.gatt.disconnect(); }
            catch { /* 蓝牙桥接可能已经结束这次连接。 */ }
            if (BluetoothInput.lastAuthorizedDevice === device && typeof navigator.bluetooth?.getDevices === "function")
                BluetoothInput.lastAuthorizedDevice = undefined;
        };
        signal?.addEventListener("abort", cancelConnect, { once: true });
        try {
            const server = await device.gatt.connect();
            signal?.throwIfAborted();
            const service = await server.getPrimaryService(BluetoothInput.serviceId);
            signal?.throwIfAborted();
            const input = await service.getCharacteristic(BluetoothInput.inputId);
            signal?.throwIfAborted();
            if (saved?.phone) {
                await BluetoothInput.authenticatePhone(service, input, saved.credential, signal);
            } else if (saved) {
                const credential = BluetoothInput.decodeHex(saved.credential);
                await input.writeValueWithResponse(Uint8Array.of(BluetoothInput.resumeDevice, ...credential));
            } else {
                await input.writeValueWithResponse(encoder.encode(`pair ${code}`));
                if (device.id) {
                    try {
                        const credential = crypto.getRandomValues(new Uint8Array(16));
                        await input.writeValueWithResponse(Uint8Array.of(BluetoothInput.rememberDevice, ...credential));
                        BluetoothInput.remember(device,
                            Array.from(credential, value => value.toString(16).padStart(2, "0")).join(""), false);
                    } catch {
                        // 旧接收程序或受限的 Safari 存储可继续用配对码连接。
                    }
                }
            }
            signal?.throwIfAborted();
            if (!device.gatt.connected)
                throw new Error("蓝牙连接已断开");
            if (saved?.phone)
                BluetoothInput.remember(device, saved.credential, true);
            return new BluetoothInput(device, input, encoder, onDisconnect);
        } catch (error) {
            if (!signal?.aborted)
                cancelConnect();
            throw error;
        } finally {
            signal?.removeEventListener("abort", cancelConnect);
        }
    }

    static decodeHex(value) {
        return Uint8Array.from(value.match(/../g), byte => parseInt(byte, 16));
    }

    static async authenticatePhone(service, input, credential, signal) {
        const key = await crypto.subtle.importKey("raw", BluetoothInput.decodeHex(credential),
            { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
        signal?.throwIfAborted();
        const challenge = await service.getCharacteristic(BluetoothInput.challengeId);
        signal?.throwIfAborted();
        const nonce = await challenge.readValue();
        if (nonce.byteLength !== BluetoothInput.proofLength)
            throw new Error("BluetoothChallengeInvalid");
        const proof = await crypto.subtle.sign("HMAC", key, nonce);
        signal?.throwIfAborted();
        await input.writeValueWithResponse(Uint8Array.of(BluetoothInput.provePhone,
            ...new Uint8Array(proof, 0, BluetoothInput.proofLength)));
    }

    static remember(device, credential, phone) {
        try {
            if (device.id)
                localStorage.setItem(BluetoothInput.credentialKey, JSON.stringify({ id: device.id, credential, phone }));
        } catch {
            // 网站存储受限时仍可使用当前连接。
        }
    }

    constructor(device, input, encoder, onDisconnect) {
        this.device = device;
        this.input = input;
        this.encoder = encoder;
        this.onDisconnect = onDisconnect;
        this.queue = [];
        this.fastMovement = input.properties?.writeWithoutResponse === true &&
            typeof input.writeValueWithoutResponse === "function";
        this.dragging = false;
        this.writing = false;
        this.closed = false;
        this.onGattDisconnect = () => this.close();
        device.addEventListener("gattserverdisconnected", this.onGattDisconnect);
        this.heartbeat = setInterval(() => {
            if (!this.connected) {
                this.close();
                return;
            }
            if (!this.writing && this.queue.length === 0)
                this.send("ping");
        }, BluetoothInput.heartbeatInterval);
    }

    get connected() {
        return !this.closed && this.device.gatt.connected;
    }

    send(message) {
        if (!this.connected)
            return false;

        if (message.startsWith("move ")) {
            const [, dx, dy] = message.split(" ");
            const tail = this.queue.at(-1);
            if (tail && typeof tail !== "string") {
                // 连续移动只保留一个待发送的增量，避免追着旧坐标移动。
                tail.x = BluetoothInput.clampMovement(tail.x + Number(dx));
                tail.y = BluetoothInput.clampMovement(tail.y + Number(dy));
                return true;
            }
            if (this.queue.length >= BluetoothInput.maxQueueLength)
                return false;
            this.queue.push({ x: Number(dx), y: Number(dy) });
        } else {
            const movePrefix = touchpadCommands.move + " ";
            const tail = this.queue.at(-1);
            if (message.startsWith(movePrefix) && typeof tail === "string" && tail.startsWith(movePrefix)) {
                // 坐标是完整触点快照，只替换尚未发送的移动帧。
                this.queue[this.queue.length - 1] = message;
                return true;
            }
            if (this.queue.length >= BluetoothInput.maxQueueLength && message !== BluetoothInput.dragRelease &&
                message !== touchpadCommands.end && message !== touchpadCommands.cancel &&
                message !== windowSwitchCommands.end && message !== windowSwitchCommands.cancel)
                return false;
            this.queue.push(message);
        }
        void this.flush();
        return true;
    }

    static clampMovement(value) {
        return Math.max(-BluetoothInput.maxMovement, Math.min(BluetoothInput.maxMovement, value));
    }

    async flush() {
        if (this.writing)
            return;

        this.writing = true;
        try {
            while (this.connected && this.queue.length > 0) {
                const message = this.queue.shift();
                if (typeof message !== "string") {
                    if (message.x || message.y)
                        await this.writeMovement(message.x, message.y);
                    continue;
                }
                await this.input.writeValueWithResponse(this.encoder.encode(message));
                if (message === BluetoothInput.dragStart)
                    this.dragging = true;
                else if (message === BluetoothInput.dragRelease)
                    this.dragging = false;
            }
        } catch {
            this.close();
        } finally {
            this.writing = false;
        }
    }

    async writeMovement(x, y) {
        const packet = this.encoder.encode(`move ${x} ${y}`);
        // 拖动和紧接点击的位移要先确认，保持光标与按键的先后顺序。
        if (this.fastMovement && !this.dragging && typeof this.queue[0] !== "string") {
            try {
                await this.input.writeValueWithoutResponse(packet);
                return;
            } catch (error) {
                if (!this.connected)
                    throw error;
                this.fastMovement = false;
            }
        }
        await this.input.writeValueWithResponse(packet);
    }

    close() {
        if (this.closed)
            return;
        this.closed = true;
        clearInterval(this.heartbeat);
        this.queue.length = 0;
        this.device.removeEventListener("gattserverdisconnected", this.onGattDisconnect);
        try {
            if (this.device.gatt.connected)
                this.device.gatt.disconnect();
        } catch {
            // 扩展可能已断开底层连接。
        } finally {
            this.onDisconnect(this);
        }
    }
}
