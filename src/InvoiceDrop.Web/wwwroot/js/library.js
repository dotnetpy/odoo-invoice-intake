// Browser work Blazor cannot do: files dragged from the computer, HEIC conversion,
// uploads with progress and cancel, and keys the item grid must keep from scrolling.

const files = new Map();
const uploads = new Map();
let receiver = null;
let next = 0;
let depth = 0;

const hasFiles = e => Array.from(e.dataTransfer?.types ?? []).includes("Files");
const targetOf = e => e.target instanceof Element ? e.target.closest("[data-drop-folder]") : null;

function head(file) {
    return file.slice(0, 16).arrayBuffer().then(buffer => {
        let text = "";
        for (const b of new Uint8Array(buffer)) text += String.fromCharCode(b);
        return btoa(text);
    });
}

async function describe(file) {
    const key = `f${++next}`;
    files.set(key, file);
    return { key, name: file.name, size: file.size, type: file.type, head: await head(file) };
}

async function deliver(list, target) {
    if (!receiver || list.length === 0) return;
    const items = [];
    for (const file of list) items.push(await describe(file));
    await receiver.invokeMethodAsync("FilesArrived", items, target);
}

let highlighted = null;
function highlight(element) {
    if (highlighted === element) return;
    highlighted?.classList.remove("drop-target");
    highlighted = element;
    highlighted?.classList.add("drop-target");
}

function onDragEnter(e) {
    if (!hasFiles(e)) return;
    e.preventDefault();
    if (depth++ === 0) receiver?.invokeMethodAsync("DragChanged", true);
}

function onDragOver(e) {
    if (!hasFiles(e)) return;
    e.preventDefault();
    e.dataTransfer.dropEffect = "copy";
    highlight(targetOf(e));
}

function onDragLeave(e) {
    if (!hasFiles(e)) return;
    if (--depth <= 0) {
        depth = 0;
        highlight(null);
        receiver?.invokeMethodAsync("DragChanged", false);
    }
}

function onDrop(e) {
    if (!hasFiles(e)) return;
    e.preventDefault();
    depth = 0;
    const target = targetOf(e)?.getAttribute("data-drop-folder") ?? null;
    highlight(null);
    receiver?.invokeMethodAsync("DragChanged", false);
    deliver(Array.from(e.dataTransfer.files), target);
}

function onDragStart(e) {
    // Firefox starts dragging an element only when the drag carries data.
    if (e.target instanceof Element && e.target.closest("[data-item-id]")) {
        e.dataTransfer.setData("text/plain", "");
        e.dataTransfer.effectAllowed = "move";
    }
}

const gridKeys = new Set(["ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight", "Home", "End", " ", "PageUp", "PageDown"]);
function onKeyDown(e) {
    if (e.target instanceof Element && e.target.closest("[data-keys='grid']") && !e.target.closest("input, textarea")) {
        if (gridKeys.has(e.key) || ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === "a")) e.preventDefault();
    }
}

export function start(dotnet) {
    receiver = dotnet;
    document.addEventListener("dragenter", onDragEnter);
    document.addEventListener("dragover", onDragOver);
    document.addEventListener("dragleave", onDragLeave);
    document.addEventListener("drop", onDrop);
    document.addEventListener("dragstart", onDragStart);
    document.addEventListener("keydown", onKeyDown);
}

export function stop() {
    receiver = null;
    document.removeEventListener("dragenter", onDragEnter);
    document.removeEventListener("dragover", onDragOver);
    document.removeEventListener("dragleave", onDragLeave);
    document.removeEventListener("drop", onDrop);
    document.removeEventListener("dragstart", onDragStart);
    document.removeEventListener("keydown", onKeyDown);
}

/** Sends the files chosen in a file input, then clears it so the same file can be chosen again. */
export function watchInput(input) {
    if (!input || input.dataset.watched) return;
    input.dataset.watched = "1";
    input.addEventListener("change", () => {
        const list = Array.from(input.files ?? []);
        input.value = "";
        deliver(list, null);
    });
}

export function pick(input) {
    input?.click();
}

/** Converts a HEIC photo to JPEG when the browser can decode it; null when it cannot. */
export async function convertHeic(key) {
    const file = files.get(key);
    if (!file) return null;
    let image;
    try {
        image = await createImageBitmap(file);
    } catch {
        image = await new Promise(resolve => {
            const url = URL.createObjectURL(file);
            const img = new Image();
            img.onload = () => { URL.revokeObjectURL(url); resolve(img); };
            img.onerror = () => { URL.revokeObjectURL(url); resolve(null); };
            img.src = url;
        });
    }

    if (!image || !image.width) return null;
    const canvas = document.createElement("canvas");
    canvas.width = image.width;
    canvas.height = image.height;
    canvas.getContext("2d").drawImage(image, 0, 0);
    const blob = await new Promise(resolve => canvas.toBlob(resolve, "image/jpeg", 0.92));
    if (!blob) return null;
    const name = file.name.replace(/\.(heic|heif)$/i, "") + ".jpg";
    files.delete(key);
    return describe(new File([blob], name, { type: "image/jpeg" }));
}

export function upload(key, url, folderId, token) {
    const file = files.get(key);
    if (!file) return false;
    const form = new FormData();
    form.append("file", file, file.name);
    if (folderId) form.append("folderId", folderId);

    const xhr = new XMLHttpRequest();
    uploads.set(key, xhr);
    xhr.upload.onprogress = e => {
        if (e.lengthComputable) receiver?.invokeMethodAsync("UploadProgress", key, e.loaded, e.total);
    };
    const finish = (status, body) => {
        uploads.delete(key);
        receiver?.invokeMethodAsync("UploadFinished", key, status, body);
    };
    xhr.onload = () => finish(xhr.status, xhr.responseText);
    xhr.onerror = () => finish(0, null);
    xhr.ontimeout = () => finish(0, null);
    xhr.onabort = () => uploads.delete(key);
    xhr.open("POST", url);
    if (token) xhr.setRequestHeader("Authorization", "Bearer " + token);
    xhr.send(form);
    return true;
}

export function cancel(key) {
    uploads.get(key)?.abort();
}

export function forget(key) {
    uploads.get(key)?.abort();
    files.delete(key);
}

export function focus(id) {
    document.querySelector(`[data-item-id="${CSS.escape(id)}"]`)?.focus();
}

export function focusSelector(selector) {
    document.querySelector(selector)?.focus();
}

export function openUrl(url) {
    window.open(url, "_blank");
}

export function download(url) {
    const a = document.createElement("a");
    a.href = url;
    a.rel = "noopener";
    document.body.appendChild(a);
    a.click();
    a.remove();
}

// Saves bytes made on the page (the CSV export) as a file.
export function saveBytes(name, type, bytes) {
    const url = URL.createObjectURL(new Blob([bytes], { type }));
    const a = document.createElement("a");
    a.href = url;
    a.download = name;
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 10000);
}

// Addresses for files read with the session's token: the API itself is never linked directly.
export function objectUrl(bytes, type) {
    return URL.createObjectURL(new Blob([bytes], { type }));
}

export function releaseUrl(url) {
    URL.revokeObjectURL(url);
}

export function openBytes(bytes, type) {
    const url = URL.createObjectURL(new Blob([bytes], { type }));
    window.open(url, "_blank");
    setTimeout(() => URL.revokeObjectURL(url), 60000);
}
