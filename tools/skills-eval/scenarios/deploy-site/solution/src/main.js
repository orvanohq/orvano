// Shows the site's public GREETING variable, which Orvano serves at runtime.
const env = window.__ORVANO_ENV__ ?? {};
document.querySelector("#greeting").textContent = env.GREETING ?? "Hello.";
