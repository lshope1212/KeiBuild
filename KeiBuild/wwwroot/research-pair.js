(() => {
    const code = location.hash.slice(1);
    if (!/^[a-f0-9]{48}$/.test(code)) return;
    history.replaceState(null, "", location.pathname);
    const form = document.getElementById("research-pair");
    form.elements.code.value = code;
    form.requestSubmit();
})();

