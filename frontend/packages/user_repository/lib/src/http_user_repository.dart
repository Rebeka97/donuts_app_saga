import 'dart:async';
import 'dart:convert';

import 'package:http/http.dart' as http;
import 'package:shared_preferences/shared_preferences.dart';

import 'models/user.dart';
import 'user_repo.dart';

class HttpUserRepository implements UserRepository {
  static const _tokenPreferenceKey = 'auth_session_token';
  static const _userPreferenceKey = 'auth_session_user';
  static const _expiryPreferenceKey = 'auth_session_expires_at';

  HttpUserRepository({
    required String baseUrl,
    http.Client? httpClient,
  })  : _baseUrl = baseUrl.endsWith('/')
            ? baseUrl.substring(0, baseUrl.length - 1)
        : baseUrl,
    _httpClient = httpClient ?? http.Client();

  final String _baseUrl;
  final http.Client _httpClient;
  final StreamController<MyUser> _userController =
      StreamController<MyUser>.broadcast();

  String? _token;
  DateTime? _tokenExpiresAt;
  MyUser _currentUser = MyUser.empty;
  Future<void>? _restoreFuture;

  @override
  Stream<MyUser> get user async* {
    await (_restoreFuture ??= _restoreSavedSession());
    yield _currentUser;
    yield* _userController.stream;
  }

  Future<void> _restoreSavedSession() async {
    final preferences = await SharedPreferences.getInstance();
    final token = preferences.getString(_tokenPreferenceKey);
    final userJson = preferences.getString(_userPreferenceKey);
    final expiryJson = preferences.getString(_expiryPreferenceKey);
    if (token == null || token.isEmpty || userJson == null) {
      await _clearPersistedSession(preferences);
      return;
    }

    try {
      final expiresAt = expiryJson == null ? null : DateTime.tryParse(expiryJson);
      if (expiryJson != null &&
          (expiresAt == null || !expiresAt.isAfter(DateTime.now()))) {
        await _clearPersistedSession(preferences);
        return;
      }

      final decoded = jsonDecode(userJson);
      if (decoded is! Map<String, dynamic>) {
        await _clearPersistedSession(preferences);
        return;
      }

      final user = _parseUser(decoded);
      if (user.userId.isEmpty || user.email.isEmpty) {
        await _clearPersistedSession(preferences);
        return;
      }

      _token = token;
      _tokenExpiresAt = expiresAt;
      _currentUser = user;
    } on FormatException {
      await _clearPersistedSession(preferences);
    }
  }

  Future<void> _persistSession(MyUser user) async {
    final token = _token;
    if (token == null || token.isEmpty) {
      throw StateError('The authentication server did not return a session token.');
    }

    final preferences = await SharedPreferences.getInstance();
    await preferences.setString(
      _userPreferenceKey,
      jsonEncode({
        'userId': user.userId,
        'email': user.email,
        'name': user.name,
        'hasActiveCart': user.hasActiveCart,
      }),
    );
    await preferences.setString(_tokenPreferenceKey, token);
    final expiresAt = _tokenExpiresAt;
    if (expiresAt == null) {
      await preferences.remove(_expiryPreferenceKey);
    } else {
      await preferences.setString(
        _expiryPreferenceKey,
        expiresAt.toUtc().toIso8601String(),
      );
    }
  }

  Future<void> _clearPersistedSession([
    SharedPreferences? preferences,
  ]) async {
    final storage = preferences ?? await SharedPreferences.getInstance();
    await storage.remove(_tokenPreferenceKey);
    await storage.remove(_userPreferenceKey);
    await storage.remove(_expiryPreferenceKey);
  }

  void _emitUser(MyUser user) {
    _currentUser = user;
    if (!_userController.isClosed) {
      _userController.add(user);
    }
  }

  Map<String, String> _headers({bool authorized = false}) {
    final headers = <String, String>{
      'Content-Type': 'application/json',
      'Accept': 'application/json',
    };
    if (authorized && _token != null && _token!.isNotEmpty) {
      headers['Authorization'] = 'Bearer $_token';
    }
    return headers;
  }

  MyUser _parseUser(Map<String, dynamic> json, {String fallbackEmail = '', String fallbackName = ''}) {
    final userObj = json['user'] is Map<String, dynamic>
        ? json['user'] as Map<String, dynamic>
        : json;

    return MyUser(
      userId: (userObj['userId'] ?? userObj['id'] ?? '').toString(),
      email: (userObj['email'] ?? fallbackEmail).toString(),
      name: (userObj['name'] ?? fallbackName).toString(),
      hasActiveCart: (userObj['hasActiveCart'] as bool?) ?? false,
    );
  }

  String? _extractToken(Map<String, dynamic> json) {
    final token = json['token'] ?? json['accessToken'] ?? json['jwt'];
    return token?.toString();
  }

  DateTime? _extractExpiry(Map<String, dynamic> json) {
    final value = json['expiresAt'];
    return value is String ? DateTime.tryParse(value) : null;
  }

  String _extractErrorMessage(http.Response response, String fallback) {
    if (response.body.isNotEmpty) {
      try {
        final decoded = jsonDecode(response.body);
        if (decoded is Map<String, dynamic>) {
          final msg = decoded['message'] ?? decoded['error'] ?? decoded['title'];
          if (msg != null && msg.toString().isNotEmpty) {
            return msg.toString();
          }
        }
      } catch (_) {
        
      }
    }
    return '$fallback (HTTP ${response.statusCode})';
  }

  @override
  Future<MyUser> signUp(MyUser myUser, String password) async {
    final response = await _httpClient.post(
      Uri.parse('$_baseUrl/auth/register'),
      headers: _headers(),
      body: jsonEncode({
        'email': myUser.email.trim(),
        'password': password,
        'name': myUser.name.trim(),
      }),
    );

    if (response.statusCode < 200 || response.statusCode >= 300) {
      throw Exception(_extractErrorMessage(response, 'Sikertelen regisztráció'));
    }

    final Map<String, dynamic> body = response.body.isNotEmpty
        ? jsonDecode(response.body) as Map<String, dynamic>
        : <String, dynamic>{};

    _token = _extractToken(body);
    _tokenExpiresAt = _extractExpiry(body);

    final createdUser = _parseUser(
      body,
      fallbackEmail: myUser.email.trim(),
      fallbackName: myUser.name.trim(),
    );

    final resolvedUser = MyUser(
      userId: createdUser.userId.isNotEmpty ? createdUser.userId : myUser.userId,
      email: createdUser.email.isNotEmpty ? createdUser.email : myUser.email.trim(),
      name: createdUser.name.isNotEmpty ? createdUser.name : myUser.name.trim(),
      hasActiveCart: createdUser.hasActiveCart,
    );

    await _persistSession(resolvedUser);
    _emitUser(resolvedUser);
    return resolvedUser;
  }

  @override
  Future<void> setUserData(MyUser user) async {
    if (_token == null || _token!.isEmpty) {
      _emitUser(user);
      return;
    }

    final response = await _httpClient.put(
      Uri.parse('$_baseUrl/auth/me'),
      headers: _headers(authorized: true),
      body: jsonEncode({
        'userId': user.userId,
        'email': user.email,
        'name': user.name,
        'hasActiveCart': user.hasActiveCart,
      }),
    );

    if (response.statusCode == 404 || response.statusCode == 405) {
      // Ha az AuthService nem támogat külön profilfrissítést, az aktuális usert frissítjük
      await _persistSession(user);
      _emitUser(user);
      return;
    }

    if (response.statusCode < 200 || response.statusCode >= 300) {
      throw Exception(_extractErrorMessage(response, 'Felhasználói adatok mentése sikertelen'));
    }

    if (response.body.isNotEmpty) {
      final decoded = jsonDecode(response.body);
      if (decoded is Map<String, dynamic>) {
        final updatedUser = _parseUser(
          decoded,
          fallbackEmail: user.email,
          fallbackName: user.name,
        );
        await _persistSession(updatedUser);
        _emitUser(updatedUser);
        return;
      }
    }

    await _persistSession(user);
    _emitUser(user);
  }

  @override
  Future<void> signIn(String email, String password) async {
    final response = await _httpClient.post(
      Uri.parse('$_baseUrl/auth/login'),
      headers: _headers(),
      body: jsonEncode({
        'email': email.trim(),
        'password': password,
      }),
    );

    if (response.statusCode < 200 || response.statusCode >= 300) {
      throw Exception(_extractErrorMessage(response, 'Hibás e-mail cím vagy jelszó'));
    }

    final Map<String, dynamic> body = response.body.isNotEmpty
        ? jsonDecode(response.body) as Map<String, dynamic>
        : <String, dynamic>{};

    _token = _extractToken(body);
    _tokenExpiresAt = _extractExpiry(body);
    final signedInUser = _parseUser(body, fallbackEmail: email.trim());
    await _persistSession(signedInUser);
    _emitUser(signedInUser);
  }

  @override
  Future<void> logOut() async {
    final token = _token;
    try {
      if (token != null && token.isNotEmpty) {
        final response = await _httpClient.post(
          Uri.parse('$_baseUrl/auth/logout'),
          headers: _headers(authorized: true),
        );
        if ((response.statusCode < 200 || response.statusCode >= 300) &&
            response.statusCode != 401) {
          throw Exception(
            _extractErrorMessage(response, 'Kijelentkezés sikertelen'),
          );
        }
      }
    } finally {
      _token = null;
      _tokenExpiresAt = null;
      await _clearPersistedSession();
      _emitUser(MyUser.empty);
    }
  }

  Future<void> dispose() async {
    await _userController.close();
    _httpClient.close();
  }
}