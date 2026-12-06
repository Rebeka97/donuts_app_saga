import 'dart:convert';

import 'package:flutter_test/flutter_test.dart';
import 'package:http/http.dart' as http;
import 'package:http/testing.dart';
import 'package:shared_preferences/shared_preferences.dart';
import 'package:user_repository/user_repository.dart';

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  test('restores a saved session after creating a new repository', () async {
    SharedPreferences.setMockInitialValues({});
    final client = MockClient((request) async {
      if (request.url.path == '/auth/login') {
        return http.Response(
          jsonEncode({
            'token': 'persisted-token',
            'expiresAt': DateTime.now()
                .toUtc()
                .add(const Duration(days: 30))
                .toIso8601String(),
            'user': {
              'userId': 'user-1',
              'email': 'test@gmail.com',
              'name': 'Donut Demo',
              'hasActiveCart': false,
            },
          }),
          200,
        );
      }
      if (request.url.path == '/auth/logout') {
        return http.Response('', 204);
      }
      throw StateError('Unexpected request: ${request.url}');
    });

    final firstRepository = HttpUserRepository(
      baseUrl: 'http://localhost:5104',
      httpClient: client,
    );
    await firstRepository.signIn('test@gmail.com', 'Test123');
    await firstRepository.dispose();

    final restoredRepository = HttpUserRepository(
      baseUrl: 'http://localhost:5104',
      httpClient: MockClient((request) async {
        if (request.url.path == '/auth/logout') {
          return http.Response('', 204);
        }
        throw StateError('Unexpected request: ${request.url}');
      }),
    );
    final user = await restoredRepository.user.first;

    expect(user.userId, 'user-1');
    expect(user.email, 'test@gmail.com');

    await restoredRepository.logOut();
    expect((await restoredRepository.user.first).userId, isEmpty);
    await restoredRepository.dispose();
  });

  test('does not restore an expired session', () async {
    SharedPreferences.setMockInitialValues({
      'auth_session_token': 'expired-token',
      'auth_session_user': jsonEncode({
        'userId': 'user-1',
        'email': 'test@gmail.com',
        'name': 'Donut Demo',
        'hasActiveCart': false,
      }),
      'auth_session_expires_at': DateTime.now()
          .toUtc()
          .subtract(const Duration(minutes: 1))
          .toIso8601String(),
    });
    final repository = HttpUserRepository(
      baseUrl: 'http://localhost:5104',
      httpClient: MockClient((request) async {
        throw StateError(
          'Restoring an expired session should not make a request.',
        );
      }),
    );

    expect((await repository.user.first).userId, isEmpty);
    expect(
      (await SharedPreferences.getInstance()).getString('auth_session_token'),
      isNull,
    );
    await repository.dispose();
  });
}
