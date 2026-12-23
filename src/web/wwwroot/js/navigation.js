const carousel = document.querySelector("[data-carousel]");

if (carousel) {
    initializeCarousel(carousel);
}

function initializeCarousel(rail) {
    const stack = rail.querySelector(".carousel-slides");
    const slides = [...rail.querySelectorAll(".carousel-slide[data-slide]")];
    const status = rail.querySelector("[data-carousel-status]");
    if (slides.length < 2 || !stack || !status) {
        return;
    }

    const reduced = window.matchMedia("(prefers-reduced-motion: reduce)");
    let center = slides.length > 2 ? 1 : 0;
    let playing = !reduced.matches;
    let hovering = window.matchMedia("(hover: hover)").matches && rail.matches(":hover");
    let timer;
    let drag;
    const wrap = index => (index + slides.length) % slides.length;

    function schedule() {
        clearTimeout(timer);
        const focus = document.activeElement;
        if (playing && !hovering && !drag && !document.hidden && !rail.contains(focus)) {
            timer = setTimeout(() => rotate(1, false), 8000);
        }
    }

    function setPlaying(value) {
        playing = value;
        rail.dataset.rotation = playing ? "playing" : "paused";
        schedule();
    }

    // During a gesture, move the real links with the finger. Only transform and
    // opacity change here. Layout and the accessible selection change on a turn.
    let tracking = false;
    function preview(turn) {
        if (reduced.matches || slides.length < 3) return;
        const amount = Math.max(-1, Math.min(1, turn));
        for (const slide of slides) {
            if (slide.hidden) continue;
            if (!tracking) slide.getAnimations?.().forEach(animation => animation.cancel());
            const slot = slide.dataset.position === "top" ? -1 : slide.dataset.position === "bottom" ? 1 : 0;
            const distance = Math.abs(slot - amount);
            const scale = (1 - .1 * distance) / (slot === 0 ? 1 : .9);
            const leaving = Math.max(0, distance - 1);
            slide.style.transform = `translateY(${-amount * (slot ? 111 : 96)}%) scale(${scale})`;
            slide.style.opacity = String(1 - leaving * leaving);
        }
        tracking = true;
    }

    function rotate(step, manual = true) {
        if (manual) setPlaying(false);
        const focusWasOnStory = stack.contains(document.activeElement);
        const animate = !reduced.matches && typeof stack.animate === "function";
        const old = new Map();
        if (animate) {
            for (const slide of slides) {
                if (!slide.hidden) old.set(slide, {
                    box: slide.getBoundingClientRect(),
                    opacity: getComputedStyle(slide).opacity,
                    position: slide.dataset.position
                });
            }
        }

        center = wrap(center + step);
        for (const [index, slide] of slides.entries()) {
            slide.getAnimations?.().forEach(animation => animation.cancel());
            slide.style.removeProperty("transform");
            slide.style.removeProperty("opacity");
            const position = index === center ? "center" :
                index === wrap(center + 1) ? "bottom" : index === wrap(center - 1) ? "top" : null;
            slide.hidden = !position;
            if (position) {
                slide.dataset.position = position;
            } else {
                delete slide.dataset.position;
            }
        }

        // Start at the current on-screen geometry, even when a turn is interrupted.
        // Match centres, so the change in height never produces an extra bounce.
        if (animate) {
            const visible = slides.filter(slide => !slide.hidden);
            const ends = visible.map(slide => slide.getBoundingClientRect());
            visible.forEach((slide, i) => {
                const end = ends[i];
                const from = old.get(slide);
                const entering = !from || (slides.length === 3 && from.position !== "center" &&
                    slide.dataset.position !== "center" && from.position !== slide.dataset.position);
                const offset = entering ? step * end.height * .65 :
                    (from.box.top + from.box.bottom - end.top - end.bottom) / 2;
                const scale = entering ? .86 : from.box.width / end.width;
                slide.animate([
                    { transform: `translateY(${offset}px) scale(${scale})`, opacity: entering ? 0 : from.opacity },
                    { transform: "none", opacity: 1 }
                ], { duration: tracking ? 330 : 425, easing: "cubic-bezier(.19,.89,.23,1.035)" });
            });
        }
        tracking = false;
        const selected = slides[center];
        if (step && focusWasOnStory) {
            selected.querySelector("a").focus({ preventScroll: true });
        }
        if (step && manual) {
            const title = selected.querySelector("a").getAttribute("aria-label") ||
                selected.querySelector("[data-slide-title]").textContent.trim();
            status.textContent = `Article ${center + 1} of ${slides.length}. ${title}`;
        }
        schedule();
    }

    rail.addEventListener("keydown", event => {
        if (event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
        if (event.key === " ") {
            event.preventDefault();
            if (!event.repeat) {
                setPlaying(!playing);
                status.textContent = playing ? "Rotation will resume when you leave recent articles." : "Rotation paused.";
            }
            return;
        }
        const step = { ArrowDown: 1, ArrowRight: 1, ArrowUp: -1, ArrowLeft: -1 }[event.key];
        if (step) {
            event.preventDefault();
            rotate(step);
        }
    });
    rail.addEventListener("focusin", schedule);
    rail.addEventListener("focusout", () => queueMicrotask(schedule));
    rail.addEventListener("pointerenter", event => {
        if (event.pointerType === "mouse") {
            hovering = true;
            schedule();
        }
    });
    rail.addEventListener("pointerleave", event => {
        if (event.pointerType === "mouse") {
            hovering = false;
            schedule();
        }
    });

    // Small trackpad deltas follow the gesture. Absorb the inertial tail so a
    // single flick doesn't skip the next headline. Leave zoom and sideways pans alone.
    let accumulated = 0;
    let lastWheel = -Infinity;
    let wheelDirection = 0;
    let wheelTurned = false;
    let lastStep = -Infinity;
    let wheelRest;
    rail.addEventListener("wheel", event => {
        if (event.ctrlKey || event.metaKey || event.altKey || event.shiftKey || !event.deltaY ||
            Math.abs(event.deltaX) >= Math.abs(event.deltaY)) return;
        event.preventDefault();
        if (drag) return;
        const now = performance.now();
        const delta = event.deltaY * (event.deltaMode === 1 ? 16 : event.deltaMode === 2 ? 100 : 1);
        const direction = Math.sign(delta);
        if (now - lastWheel > 140 || direction !== wheelDirection) {
            accumulated = 0;
            wheelTurned = false;
        }
        lastWheel = now;
        wheelDirection = direction;
        if (wheelTurned && (now - lastStep < 175 || Math.abs(delta) < 48)) return;
        clearTimeout(wheelRest);
        accumulated += delta;
        if (Math.abs(accumulated) >= 32) {
            wheelTurned = true;
            lastStep = now;
            rotate(direction);
        } else {
            preview(accumulated / 78);
            wheelRest = setTimeout(() => {
                if (tracking && !drag) rotate(0, false);
                accumulated = 0;
            }, 125);
        }
    }, { passive: false });

    let suppressTap = false;
    stack.addEventListener("pointerdown", event => {
        if (!event.isPrimary) return;
        suppressTap = false;
        if (event.pointerType === "mouse") return;
        clearTimeout(wheelRest);
        drag = {
            id: event.pointerId, x: event.clientX, y: event.clientY,
            lastY: event.clientY, time: event.timeStamp, velocity: 0,
            pitch: Math.max(76, stack.offsetHeight / Math.min(slides.length, 3)), moved: false
        };
        schedule();
    });
    stack.addEventListener("pointermove", event => {
        if (drag?.id !== event.pointerId) return;
        let distance = drag.y - event.clientY;
        if (!drag.moved) {
            if (Math.abs(distance) < 6 || Math.abs(distance) <= Math.abs(drag.x - event.clientX)) return;
            stack.setPointerCapture(event.pointerId);
            drag.moved = true;
            suppressTap = true;
            setPlaying(false);
        }
        drag.velocity = (drag.lastY - event.clientY) / Math.max(1, event.timeStamp - drag.time);
        drag.time = event.timeStamp;
        drag.lastY = event.clientY;
        if (Math.abs(distance) >= drag.pitch) {
            const step = Math.sign(distance);
            preview(step);
            rotate(step);
            drag.y -= step * drag.pitch;
            distance = drag.y - event.clientY;
        }
        preview(distance / drag.pitch);
    });
    function finishDrag(event) {
        if (drag?.id !== event.pointerId) return;
        const gesture = drag;
        drag = null;
        if (!gesture.moved) {
            if (tracking) rotate(0, false);
            else schedule();
            return;
        }
        const distance = gesture.y - gesture.lastY;
        const flick = event.timeStamp - gesture.time < 90 && gesture.velocity * Math.sign(distance) > .42;
        const threshold = flick ? 13 : gesture.pitch * .4;
        const commit = event.type === "pointerup" && Math.abs(distance) >= threshold;
        rotate(commit ? Math.sign(distance) : 0);
    }
    stack.addEventListener("pointerup", finishDrag);
    stack.addEventListener("pointercancel", finishDrag);
    stack.addEventListener("lostpointercapture", event => {
        if (event.target === stack) finishDrag(event);
    });
    stack.addEventListener("click", event => {
        if (suppressTap && event.detail > 0) event.preventDefault();
        suppressTap = false;
    }, true);
    document.addEventListener("visibilitychange", schedule);
    reduced.addEventListener("change", () => {
        if (reduced.matches) {
            setPlaying(false);
            rotate(0, false);
        }
    });
    stack.classList.add("is-rotatable");
    const help = rail.querySelector("#recent-help");
    if (help) {
        help.hidden = false;
        rail.setAttribute("aria-describedby", help.id);
        rail.setAttribute("aria-keyshortcuts", "ArrowUp ArrowDown Space");
    }
    setPlaying(playing);
}

const motionAllowed = window.matchMedia("(prefers-reduced-motion: no-preference)");
function scrollToReading(element) {
    element.scrollIntoView({ block: "center", behavior: motionAllowed.matches ? "smooth" : "instant" });
}

function plainClick(event) {
    return !event.defaultPrevented && event.button === 0 && !event.altKey &&
        !event.ctrlKey && !event.metaKey && !event.shiftKey;
}

const viewer = document.querySelector(".story-viewer");
if (viewer && typeof viewer.showModal === "function") {
    const pictures = [...document.querySelectorAll(".illustrated-story a.story-zoom")];
    const count = viewer.querySelector("[data-viewer-count]");
    const figure = viewer.querySelector("figure");
    const original = viewer.querySelector("[data-viewer-original]");
    let current = 0;
    let opener;
    let closing = false;
    function openTransform() {
        const a = opener.getBoundingClientRect();
        const b = viewer.getBoundingClientRect();
        const x = (a.left + a.right - b.left - b.right) / 2;
        const y = (a.top + a.bottom - b.top - b.bottom) / 2;
        return `translate(${x}px, ${y}px) scale(${Math.min(1, a.width / b.width)})`;
    }
    function closePicture() {
        if (closing) return;
        if (!motionAllowed.matches || !viewer.animate) {
            viewer.close();
            return;
        }
        closing = true;
        viewer.getAnimations?.().forEach(animation => animation.cancel());
        const exit = viewer.animate([{ transform: "none", opacity: 1 }, { transform: openTransform(), opacity: 0 }],
            { duration: 185, easing: "cubic-bezier(.45,0,.7,.5)" });
        exit.onfinish = () => viewer.close();
    }
    function showPicture(index) {
        if (closing) return;
        const step = Math.sign(index - current);
        current = (index + pictures.length) % pictures.length;
        const link = pictures[current];
        const thumb = link.querySelector("img");
        const width = Number(thumb.getAttribute("width"));
        const height = Number(thumb.getAttribute("height"));
        // Keep the viewer at its final size as the full-resolution image arrives.
        figure.style.setProperty("--picture-width", width + "px");
        figure.style.setProperty("--picture-ratio", String(width / height));
        const image = new Image(width, height);
        image.alt = thumb.alt;
        original.href = link.href;
        image.src = thumb.currentSrc || thumb.src;
        figure.replaceChildren(image);
        if (image.src !== link.href) {
            // Show the cached article picture throughout the zoom, including on slow connections.
            const full = new Image();
            full.src = link.href;
            full.decode().then(() => {
                if (image.isConnected) image.src = full.src;
            }).catch(() => { /* Keep the preview and the direct full-size link. */ });
        }
        if (viewer.open && motionAllowed.matches && image.animate) {
            image.animate([{ transform: `translateX(${step * 16}px)`, opacity: .8 }, { transform: "none", opacity: 1 }],
                { duration: 210, easing: "ease-out" });
        }
        count.textContent = pictures.length > 1 ? (current + 1) + " / " + pictures.length : "";
    }

    pictures.forEach((link, index) => link.addEventListener("click", event => {
        if (!plainClick(event)) return;
        event.preventDefault();
        opener = link;
        showPicture(index);
        viewer.showModal();
        if (motionAllowed.matches && viewer.animate) {
            viewer.animate([{ transform: openTransform(), opacity: .6 }, { transform: "none", opacity: 1 }],
                { duration: 285, easing: "cubic-bezier(.2,.8,.23,1)" });
        }
    }));
    for (const step of viewer.querySelectorAll("[data-viewer-step]")) {
        step.hidden = pictures.length < 2;
        step.addEventListener("click", () => showPicture(current + Number(step.dataset.viewerStep)));
    }
    viewer.addEventListener("keydown", event => {
        if (pictures.length < 2 || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
        if (event.key === "ArrowRight" || event.key === "ArrowLeft") {
            event.preventDefault();
            showPicture(current + (event.key === "ArrowRight" ? 1 : -1));
        }
    });
    viewer.querySelector("[data-viewer-close]").addEventListener("click", closePicture);
    viewer.addEventListener("click", event => {
        if (event.target === viewer) closePicture();
    });
    viewer.addEventListener("cancel", event => {
        event.preventDefault();
        closePicture();
    });
    viewer.addEventListener("close", () => {
        closing = false;
        figure.replaceChildren();
        opener.focus({ preventScroll: true });
    });
}

for (const launch of document.querySelectorAll(".video-viewport .video-launch[data-video-id]")) {
    const id = launch.dataset.videoId;
    if (!/^[A-Za-z0-9_-]{11}$/.test(id)) {
        continue;
    }

    const viewport = launch.closest(".video-viewport");
    const figure = viewport.closest("figure");
    const fullscreen = figure?.querySelector("[data-video-fullscreen]");
    const status = figure?.querySelector("[data-video-status]");
    const title = launch.dataset.videoTitle || "YouTube video";
    let player;

    function openPlayer(start = null) {
        const embed = `https://www.youtube-nocookie.com/embed/${id}?autoplay=1&playsinline=1`;
        const url = start === null ? embed : embed + "&start=" + start;
        if (player) {
            if (start !== null) player.src = url;
            return player;
        }

        player = document.createElement("iframe");
        player.className = "web-player";
        player.title = title;
        player.referrerPolicy = "strict-origin-when-cross-origin";
        player.allow = "autoplay; encrypted-media; picture-in-picture; fullscreen";
        player.allowFullscreen = true;
        player.src = url;
        launch.replaceWith(player);

        if (fullscreen) {
            fullscreen.textContent = "Full screen";
            fullscreen.setAttribute("aria-label", `Full screen for ${title}`);
        }
        return player;
    }

    launch.addEventListener("click", (event) => {
        if (!plainClick(event)) return;

        event.preventDefault();
        const restoreFocus = document.activeElement === launch;
        const player = openPlayer();
        if (restoreFocus) {
            player.focus({ preventScroll: true });
        }
    });

    const story = launch.closest(".illustrated-story");
    if (story) {
        // The timestamp links also work as direct YouTube links without JavaScript.
        let origin;
        const back = document.createElement("button");
        back.className = "chapter-back";
        back.textContent = "Back to passage";
        back.addEventListener("click", () => {
            back.remove();
            origin.focus({ preventScroll: true });
            scrollToReading(origin);
        });
        for (const chapter of story.querySelectorAll("a[data-chapter]")) {
            const start = Number(chapter.dataset.chapter);
            if (!Number.isSafeInteger(start) || start < 0 ||
                new URL(chapter.href).searchParams.get("v") !== id) continue;
            chapter.addEventListener("click", event => {
                if (!plainClick(event)) return;
                event.preventDefault();
                origin = chapter;
                const frame = openPlayer(start);
                figure.querySelector("figcaption").append(back);
                frame.focus({ preventScroll: true });
                scrollToReading(figure);
            });
        }
    }

    if (fullscreen && document.fullscreenEnabled && typeof viewport.requestFullscreen === "function") {
        fullscreen.setAttribute("aria-label", `Play full screen (${title})`);
        fullscreen.hidden = false;
        fullscreen.addEventListener("click", async () => {
            if (status) {
                status.hidden = true;
                status.textContent = "";
            }
            try {
                const request = viewport.requestFullscreen();
                openPlayer();
                await request;
            } catch {
                if (status) {
                    status.hidden = false;
                    status.textContent = "Full screen is unavailable. The video is open on this page.";
                }
            }
            openPlayer().focus({ preventScroll: true });
        });
    }
}
