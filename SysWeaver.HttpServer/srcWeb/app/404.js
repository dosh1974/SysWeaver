/**
 * @file app/404.js - the script of the 404 page (app/404.html), loaded synchronously in the head (before the body is drawn, so nothing flashes).
 * Inside a frame of the same site (the application shell, or another page of the app) the "Home" button is hidden: going "home" there
 * would load the start page inside the frame, and the person navigates to another page with the shell's menu instead.
 * A frame of another site (the parent can't be read) and the page on its own keep the button.
 * No dependencies (the page has no framework), never throws.
 */
(function () {
    try {
        if (window.top !== window.self && window.top.location.origin === window.location.origin)
            document.documentElement.classList.add("NotFoundInFrame");
    }
    catch (e) {
        //  The parent is another site: keep the button
    }
})();
