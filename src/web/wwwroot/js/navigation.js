const carousel = document.querySelector("[data-carousel]");

if (carousel) {
    initializeCarousel(carousel);
}

function initializeCarousel(carousel) {
    const slides = [...carousel.querySelectorAll(".carousel-slide[data-slide]")];
    if (slides.length < 2) {
        return;
    }

    const controls = carousel.querySelector("[data-carousel-controls]");
    const previous = carousel.querySelector("[data-previous]");
    const next = carousel.querySelector("[data-next]");
    const toggle = carousel.querySelector("[data-toggle]");
    const dots = [...carousel.querySelectorAll("[data-dot]")];
    const status = carousel.querySelector("[data-carousel-status]");
    if (!controls || !previous || !next || !toggle || !status || dots.length !== slides.length) {
        return;
    }

    const rotationInterval = 8000;
    const reducedMotion = window.matchMedia("(prefers-reduced-motion: reduce)");
    let index = 0;
    let rotationPreference = null;
    let pointerInside = window.matchMedia("(hover: hover)").matches && carousel.matches(":hover");
    let timer;

    function updateTimer() {
        window.clearTimeout(timer);
        const rotationRequested = rotationPreference ?? !reducedMotion.matches;
        const active = document.activeElement;
        const focusBlocksRotation = carousel.contains(active) &&
            !(active === toggle && rotationPreference === true);

        if (rotationRequested && !pointerInside && !focusBlocksRotation && !document.hidden) {
            timer = window.setTimeout(() => show(index + 1, false), rotationInterval);
        }
    }

    function updateRotationControl() {
        const rotationRequested = rotationPreference ?? !reducedMotion.matches;
        const action = rotationRequested ? "Pause" : "Play";
        toggle.textContent = action;
        toggle.setAttribute("aria-label", `${action} automatic article rotation`);
        updateTimer();
    }

    function show(requestedIndex, announce) {
        const nextIndex = (requestedIndex + slides.length) % slides.length;
        if (nextIndex !== index) {
            const oldSlide = slides[index];
            const newSlide = slides[nextIndex];
            const title = newSlide.querySelector("[data-slide-title]") || newSlide.querySelector("a");

            newSlide.hidden = false;
            if (oldSlide.contains(document.activeElement)) {
                const link = newSlide.querySelector("a");
                (link || next).focus({ preventScroll: true });
            }
            oldSlide.hidden = true;

            dots[index].removeAttribute("aria-current");
            dots[nextIndex].setAttribute("aria-current", "true");
            index = nextIndex;

            if (announce) {
                const position = `Article ${index + 1} of ${slides.length}.`;
                status.textContent = title ? `${position} ${title.textContent.trim()}` : position;
            }
        }
        updateTimer();
    }

    previous.addEventListener("click", () => show(index - 1, true));
    next.addEventListener("click", () => show(index + 1, true));
    dots.forEach((dot, dotIndex) => {
        dot.addEventListener("click", () => show(dotIndex, true));
    });
    toggle.addEventListener("click", () => {
        rotationPreference = !(rotationPreference ?? !reducedMotion.matches);
        updateRotationControl();
    });

    carousel.addEventListener("keydown", (event) => {
        if (event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) {
            return;
        }
        if (event.key === "ArrowLeft" || event.key === "ArrowRight") {
            event.preventDefault();
            show(index + (event.key === "ArrowLeft" ? -1 : 1), true);
        }
    });
    carousel.addEventListener("focusin", (event) => {
        // Pointer hover suspends rotation without changing the action on the toggle.
        if (event.target.matches(":focus-visible")) {
            rotationPreference = false;
            updateRotationControl();
        } else {
            updateTimer();
        }
    });
    carousel.addEventListener("focusout", () => queueMicrotask(updateTimer));
    carousel.addEventListener("pointerenter", (event) => {
        if (event.pointerType !== "touch") {
            pointerInside = true;
            updateTimer();
        }
    });
    carousel.addEventListener("pointerleave", (event) => {
        if (event.pointerType !== "touch") {
            pointerInside = false;
            updateTimer();
        }
    });
    document.addEventListener("visibilitychange", updateTimer);
    reducedMotion.addEventListener("change", () => {
        if (reducedMotion.matches && rotationPreference === true) {
            rotationPreference = null;
        }
        updateRotationControl();
    });

    dots[0].setAttribute("aria-current", "true");
    controls.hidden = false;
    updateRotationControl();
}

for (const launch of document.querySelectorAll(".video-viewport .video-launch[data-video-id]")) {
    launch.addEventListener("click", (event) => {
        const id = launch.dataset.videoId;
        if (event.defaultPrevented || event.button !== 0 || event.altKey || event.ctrlKey ||
            event.metaKey || event.shiftKey || !/^[A-Za-z0-9_-]{11}$/.test(id)) {
            return;
        }

        event.preventDefault();
        const restoreFocus = document.activeElement === launch;
        const player = document.createElement("iframe");
        player.className = "web-player";
        player.title = launch.dataset.videoTitle || "YouTube video";
        player.referrerPolicy = "strict-origin-when-cross-origin";
        player.allow = "autoplay; encrypted-media; picture-in-picture; fullscreen";
        player.allowFullscreen = true;
        player.src = `https://www.youtube-nocookie.com/embed/${id}?autoplay=1&playsinline=1`;
        launch.replaceWith(player);

        if (restoreFocus) {
            player.focus({ preventScroll: true });
        }
    });
}
