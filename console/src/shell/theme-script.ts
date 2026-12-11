/** The storage key for the theme choice: `system`, `light` or `dark`. */
export const themeStorageKey = "orvano-theme";

/**
 * Applies the stored theme choice to `<html>` (`data-theme` and `color-scheme`), resolving System and anything
 * unknown from the OS. The root layout runs it from `<head>`: while `<body>` does not exist yet the browser renders
 * no frame, so the choice holds from the first paint even when the document arrives in several chunks. next-themes'
 * own script sits in `<body>`, where a frame can already have painted the OS theme. It still runs and sets the same
 * values, and next-themes keeps the theme live after that.
 */
export const themeScript = `(function(){try{var d=document.documentElement,t=localStorage.getItem(${JSON.stringify(themeStorageKey)});if(t!=="light"&&t!=="dark")t=matchMedia("(prefers-color-scheme: dark)").matches?"dark":"light";d.setAttribute("data-theme",t);d.style.colorScheme=t}catch(e){}})()`;
