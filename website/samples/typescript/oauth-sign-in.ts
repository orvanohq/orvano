// Signs in with Google from a browser page, with the TypeScript SDK. Load it as a module on the page your
// redirect_url points at (a page of one of your project's web platforms), served with Referrer-Policy: no-referrer:
// <button id="google">Sign in with Google</button> <p id="status"></p>
// <script type="module" src="./oauth-sign-in.js"></script>
import { createClient } from "orvano";

const orvano = createClient({
  url: "https://orvano.example.com",
  project: "prj_01jaaaaaaaaaaaaaaaaaaaaaaa",
});

const status = document.querySelector("#status");
const show = (text: string) => {
  if (status !== null) {
    status.textContent = text;
  }
};

// 1. On a button press, start the sign in. The SDK keeps a PKCE verifier in this browser and sends it to Google.
document.querySelector("#google")?.addEventListener("click", () => {
  void orvano.startOAuth({
    provider: "google",
    redirectUrl: new URL(location.pathname, location.origin),
  });
});

// 2. Back from Google through Orvano, the page address carries orvano_action=oauth. handleEmailLink removes the
//    orvano_ parameters from the address, then trades the one time code and the kept verifier for a session.
const result = await orvano.handleEmailLink();
if (result?.action === "oauth") {
  if ("user" in result) {
    // Show who signed in, so someone sent here by a stranger sees the wrong account at once.
    show(`Signed in as ${result.user.email ?? result.user.id}`);
  } else if ("error" in result) {
    show(
      result.error === "auth.oauth_cancelled"
        ? "You cancelled the sign in."
        : `The sign in did not finish (${result.error}). Try again.`,
    );
  }
}
