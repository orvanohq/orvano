/** The storage key for the theme choice: `system`, `light` or `dark`. */
export const themeStorageKey = "orvano-theme";

/**
 * Applies the stored theme choice to `<html>` (`data-theme` and `color-scheme`), resolving System and anything
 * unknown from the OS. The page plugin writes it inline into `<head>` of every HTML file (spec 0074, "Theme"): while
 * `<body>` does not exist yet the browser renders no frame, so the choice holds from the first paint. `ThemeProvider`
 * (`theme.tsx`) keeps the theme live after that.
 */
export const themeScript = `(function(){try{var d=document.documentElement,t=localStorage.getItem(${JSON.stringify(themeStorageKey)});if(t!=="light"&&t!=="dark")t=matchMedia("(prefers-color-scheme: dark)").matches?"dark":"light";d.setAttribute("data-theme",t);d.style.colorScheme=t}catch(e){}})()`;
