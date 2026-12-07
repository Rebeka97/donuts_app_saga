# Flutter frontend

The client provides the catalog, authentication, cart, order tracking and
operator-state filters. The backend must be running before signing in or
placing orders; see the [backend guide](../backend/README.md).

## Prerequisites

- [Flutter SDK](https://docs.flutter.dev/get-started/install) with Dart
  3.13 or newer in the 3.x series (tested with Flutter 3.47.0). Install its
  platform prerequisites and run `flutter doctor`.
- Recommended IDE: [Visual Studio Code](https://code.visualstudio.com/) with
  the Flutter and Dart extensions, or Android Studio with its Flutter plugin.
- For the recommended web demo, install Chrome. For Windows desktop, install
  Visual Studio with the **Desktop development with C++** workload.

Open the repository in your IDE. The commands below are PowerShell commands
run from the repository root.

## Run the web app

Start the backend first, then in a separate terminal:

```powershell
cd .\frontend
flutter pub get
flutter devices
flutter run -d chrome
```

For Windows desktop, use `flutter run -d windows` instead. The development
client connects to Order at `localhost:5101`, Inventory at `localhost:5102`,
and Auth at `localhost:5104`. These addresses work when the app and backend
run on the same machine. The backend guide contains the local demo login.
The images are served through InventoryService; a placeholder is shown if the
remote image is unavailable.

After accepting an order, checkout waits up to 15 seconds for the Saga result.
Only `Completed` is shown as successful; cancellation and operator review are
shown separately. If the result is still pending or cannot be checked, use
Order History rather than submitting the order again.

## Tests

From `frontend`:

```powershell
flutter test
flutter analyze
```

The authentication repository also has its own tests:

```powershell
cd .\packages\user_repository
flutter test
```

## Directory guide and platforms

- `lib/`: UI, state management and application code.
- `packages/`: local `user_repository` and `donut_repository` dependencies.
- `assets/`: bundled font and logo.
- `test/`: app widget and cart tests.
- `web/`, `windows/`, `android/`, `ios/`: Flutter platform host projects,
  not copies of the application. Web and Windows are the documented local demo
  targets. Linux and macOS host projects are not included.

Flutter and IDEs may create local folders such as `.dart_tool/`, `build/` and
platform `ephemeral/` directories. They are generated, ignored by Git and not
needed in the repository. Flutter can also regenerate ignored Linux/macOS
plugin files locally; these are not complete platform host projects.

The Android and iOS projects are retained for future mobile development, but
the current API addresses are hard-coded to `localhost`. On an emulator or
physical device this is not the host machine; mobile use also requires
appropriate networking, HTTP transport security settings, and reachable
backend addresses. Compose currently binds ports to loopback only. These mobile
configurations have not been verified by the web/Windows instructions above.
