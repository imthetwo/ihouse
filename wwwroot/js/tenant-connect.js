"use strict";

document.addEventListener("DOMContentLoaded", function () {
    const form = document.getElementById("connectContractForm");
    const input = document.getElementById("code");
    const button = document.getElementById("connectSubmitButton");
    const buttonText = document.getElementById("connectButtonText");
    if (!(form instanceof HTMLFormElement) || !(input instanceof HTMLInputElement) ||
        !(button instanceof HTMLButtonElement)) return;
    form.addEventListener("submit", function (event) {
        input.value = input.value.trim();
        if (button.disabled || !input.value) {
            event.preventDefault();
            if (!input.value) input.focus();
            return;
        }
        button.disabled = true;
        if (buttonText) buttonText.textContent = "Connecting...";
    });
});
