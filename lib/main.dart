import 'package:donuts_app/app.dart';
import 'package:donuts_app/simple_bloc_observer.dart';
import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:user_repository/user_repository.dart';

void main() {
  WidgetsFlutterBinding.ensureInitialized();

  final UserRepository userRepository = HttpUserRepository(
    baseUrl: 'http://localhost:5104',
  );

  Bloc.observer = SimpleBlocObserver();
  runApp(MainApp(userRepository));
}