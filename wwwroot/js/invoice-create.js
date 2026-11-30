"use strict";

document.addEventListener("DOMContentLoaded", function () {
    const contract = document.getElementById("ContractId");
    const invoiceDate = document.getElementById("InvoiceDate");
    const dueDate = document.getElementById("DueDate");
    const info = document.getElementById("contractInfo");
    const error = document.getElementById("contractLoadError");
    const submit = document.getElementById("createInvoiceButton");
    const contractStart = document.getElementById("contractStart");
    const contractEnd = document.getElementById("contractEnd");
    const contractRent = document.getElementById("contractRent");
    const contractUtilities = document.getElementById("contractUtilities");
    const retry = document.getElementById("retryContract");
    if (!(contract instanceof HTMLSelectElement) || !(invoiceDate instanceof HTMLInputElement) ||
        !(dueDate instanceof HTMLInputElement) || !(submit instanceof HTMLButtonElement) || !info || !error ||
        !contractStart || !contractEnd || !contractRent || !contractUtilities || !retry) return;
    const url = contract.closest("form")?.dataset.periodUrl;
    if (!url) return;
    let request;

    function dateISO(date) {
        return date.getFullYear() + "-" + String(date.getMonth() + 1).padStart(2, "0") + "-" + String(date.getDate()).padStart(2, "0");
    }

    const updateDueDate = () => {
        if (!invoiceDate.value) return;
        const date = new Date(invoiceDate.value + "T12:00:00");
        date.setDate(date.getDate() + 7);
        dueDate.min = invoiceDate.value;
        dueDate.value = dateISO(date);
    };

    const loadContract = async (resetDates) => {
        if (request) request.abort();
        info.classList.add("d-none");
        error.classList.add("d-none");
        submit.disabled = true;
        invoiceDate.removeAttribute("min");
        invoiceDate.removeAttribute("max");
        if (!contract.value || contract.value === "0") return;

        const current = new AbortController();
        request = current;
        try {
            const query = new URLSearchParams({ id: contract.value });
            if (!resetDates && invoiceDate.value) query.set("invoiceDate", invoiceDate.value);
            const response = await fetch(url + "?" + query, {
                signal: current.signal, headers: { Accept: "application/json" }
            });
            if (!response.ok) throw new Error("Contract unavailable");
            const data = await response.json();
            if (request !== current) return;
            invoiceDate.min = data.startDate;
            invoiceDate.max = data.endDate;
            if (resetDates || !invoiceDate.value || invoiceDate.value < data.startDate || invoiceDate.value > data.endDate) {
                const today = dateISO(new Date());
                invoiceDate.value = today < data.startDate ? data.startDate : today > data.endDate ? data.endDate : today;
            }
            if (resetDates || !dueDate.value || dueDate.value < invoiceDate.value) updateDueDate();
            else dueDate.min = invoiceDate.value;

            function displayDate(value) { return value.split("-").reverse().join("/"); }
            contractStart.textContent = displayDate(data.startDate);
            contractEnd.textContent = displayDate(data.endDate);
            contractRent.textContent = new Intl.NumberFormat("en-US", {
                style: "currency", currency: "USD"
            }).format(data.monthlyRent);
            info.classList.remove("d-none");
            const rate = (value, unit) => value == null ? "Not included" : `$${value.toFixed(2)}/${unit}`;
            contractUtilities.textContent = data.billingError ||
                `Electricity: ${rate(data.electricity, "kWh")} · Water: ${rate(data.water, "m³")}`;
            submit.disabled = Boolean(data.billingError);
        } catch (failure) {
            if (failure.name !== "AbortError" && request === current) error.classList.remove("d-none");
        } finally {
            if (request === current) request = null;
        }
    };

    contract.addEventListener("change", () => loadContract(true));
    invoiceDate.addEventListener("change", () => {
        updateDueDate();
        loadContract(false);
    });
    retry.addEventListener("click", () => loadContract(false));
    document.querySelectorAll(".invoice-date-input").forEach(input => {
        if (!(input instanceof HTMLInputElement)) return;
        input.addEventListener("click", () => {
            try { input.showPicker?.(); } catch { /* The native date input still works. */ }
        });
    });
    loadContract(false);
});
