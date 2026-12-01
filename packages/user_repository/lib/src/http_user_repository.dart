import 'dart:async';
import 'dart:convert';

import 'package:http/http.dart' as http;

import 'models/user.dart';
import 'user_repo.dart';

class HttpUserRepository implements UserRepository {
  HttpUserRepository({
    required String baseUrl,
    http.Client? httpClient,
  })  : _baseUrl = baseUrl.endsWith('/')
            ? baseUrl.substring(0, baseUrl.length - 1)
            : baseUrl,
        _httpClient = httpClient ?? http.Client() {
    _userController.add(MyUser.empty);
  }

  final String _baseUrl;
  final http.Client _httpClient;
  final StreamController<MyUser> _userController =
      StreamController<MyUser>.broadcast();

  String? _token;
  MyUser _currentUser = MyUser.empty;

  @override
  Stream<MyUser> get user async* {
    yield _currentUser;
    yield* _userController.stream;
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
      _emitUser(user);
      return;
    }

    if (response.statusCode < 200 || response.statusCode >= 300) {
      throw Exception(_extractErrorMessage(response, 'Felhasználói adatok mentése sikertelen'));
    }

    if (response.body.isNotEmpty) {
      final decoded = jsonDecode(response.body);
      if (decoded is Map<String, dynamic>) {
        _emitUser(_parseUser(decoded, fallbackEmail: user.email, fallbackName: user.name));
        return;
      }
    }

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
    final signedInUser = _parseUser(body, fallbackEmail: email.trim());
    _emitUser(signedInUser);
  }

  @override
  Future<void> logOut() async {
    _token = null;
    _emitUser(MyUser.empty);
  }

  Future<void> dispose() async {
    await _userController.close();
    _httpClient.close();
  }
}