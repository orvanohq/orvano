// What `orvano/server` loads in a browser or React Native bundle (the `browser` and `react-native` export
// conditions): it throws, so a server key never ships in an app (spec 0019, AC-14).

import { OrvanoError } from "./core/errors.ts";
import { serverOnlyMessage } from "./core/create-admin-client.ts";

throw new OrvanoError(serverOnlyMessage);
