// Start: loads the settings and the first scan, then listens to the add-in. Loaded last.

(async () => {
    input = await invoke("read_settings");
    settings = {...input.defaults, ...input.settings};
    savedSettings = JSON.stringify(settings);
    $("#app-version").textContent = "Version " + input.version;
    $("#dxf-version").replaceChildren(...input.dxfVersions.map(version => {
        const option = document.createElement("option");
        option.value = version.key;
        option.textContent = version.name;
        return option;
    }));
    buildFormatDefaults();
    buildFormatOptions();
    buildFolderNames();
    presets = (input.presets ?? []).map(validatePreset).filter(Boolean);
    activePreset = input.activePreset ?? "";
    syncControls();
    applyScan(input.scan ?? {});
    setHostStatus(input.scan?.message, input.scan ? !input.scan.ok : false);
    update();
    listenToHost();
})();
