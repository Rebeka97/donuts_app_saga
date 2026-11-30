import 'dart:async';

import 'models/user.dart';
import 'user_repo.dart';

class UnconfiguredUserRepository implements UserRepository {
  @override
  Stream<MyUser> get user => Stream.value(MyUser.empty);

  StateError _backendUnavailable() => StateError(
    'Authentication is unavailable: the backend is not configured.',
  );

  @override
  Future<MyUser> signUp(MyUser myUser, String password) async {
    throw _backendUnavailable();
  }

  @override
  Future<void> setUserData(MyUser user) async {
    throw _backendUnavailable();
  }

  @override
  Future<void> signIn(String email, String password) async {
    throw _backendUnavailable();
  }

  @override
  Future<void> logOut() async {
    throw _backendUnavailable();
  }
}
