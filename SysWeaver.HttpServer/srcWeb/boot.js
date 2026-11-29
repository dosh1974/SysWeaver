//  (moved out of the page: the script policy allows no inline scripts)
    //  (the sidebar as the shell will show it: the stored pinned choice, else unpinned like the original shell, Params.AutoPinWidth 0)
    try {
        const v = localStorage.getItem("SysWeaver.Pinned");
        const pinned = v === "true";
        document.querySelector(".sw-boot").dataset.menu = pinned ? "pinned" : "rail";
    }
    catch {
        document.querySelector(".sw-boot").dataset.menu = "rail";
    }
