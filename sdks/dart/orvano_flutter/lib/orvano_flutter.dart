/// Orvano for Flutter apps on iOS and Android (spec 0025): the Orvano client
/// with its session kept in secure storage, Google and Apple sign in, emailed
/// links, and widgets that follow the sign in state.
///
/// This library exports everything `package:orvano/orvano.dart` does, so an
/// app imports only this one. It never exports the server library: an app
/// holds no server key.
library;

export 'package:orvano/orvano.dart';

export 'src/errors.dart' show OrvanoSignInException;
export 'src/orvano_flutter.dart' show OrvanoFlutter, OrvanoGoogleOptions;
export 'src/secure_session_storage.dart' show SecureSessionStorage;
export 'src/upload_file.dart' show OrvanoUploadFile;
export 'src/widgets.dart' show AuthStateBuilder, OrvanoProvider;
