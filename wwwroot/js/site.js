"use strict";

function hideFailedImage(image) {
    if (image instanceof HTMLImageElement && image.hasAttribute("data-hide-on-error")) {
        image.remove();
    }
}

document.addEventListener("error", function (event) {
    hideFailedImage(event.target);
}, true);

document.querySelectorAll("img[data-hide-on-error]").forEach(function (image) {
    if (image instanceof HTMLImageElement && image.complete && image.naturalWidth === 0) hideFailedImage(image);
});

document.addEventListener("submit", function (event) {
    if (!(event.target instanceof HTMLFormElement)) return;
    const message = event.target.dataset.confirm;
    if (message && !window.confirm(message)) event.preventDefault();
});

document.addEventListener("click", function (event) {
    if (!(event.target instanceof Element)) return;
    const button = event.target.closest("[data-go-back]");
    if (!(button instanceof HTMLElement)) return;
    if (window.history.length > 1) window.history.back();
    else if (button.dataset.backUrl) window.location.assign(button.dataset.backUrl);
});
