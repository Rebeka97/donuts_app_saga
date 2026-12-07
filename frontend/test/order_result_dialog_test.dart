import 'dart:convert';

import 'package:donuts_app/screens/home/blocs/cart/cart.dart';
import 'package:donuts_app/screens/home/views/cart_screen.dart';
import 'package:donut_repository/donut_repository.dart';
import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:http/http.dart' as http;
import 'package:http/testing.dart';

void main() {
  testWidgets('selected payment simulation is sent with the order', (
    tester,
  ) async {
    final cartCubit = _cartWithDonut();
    Map<String, dynamic>? sentOrder;
    Uri? requestUri;
    final client = MockClient((request) async {
      requestUri = request.url;
      sentOrder = jsonDecode(request.body) as Map<String, dynamic>;
      return http.Response('{"orderId":"order-1","state":0}', 202);
    });

    await tester.pumpWidget(
      BlocProvider.value(
        value: cartCubit,
        child: MaterialApp(home: CartScreen(httpClient: client)),
      ),
    );
    await tester.tap(find.text('Simulate payment failure'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('Temporary payment failure'));
    await tester.pumpAndSettle();
    expect(find.text('Simulation: Temporary payment failure'), findsOneWidget);

    await tester.tap(find.text('Place Order'));
    await tester.pumpAndSettle();
    expect(sentOrder!['paymentSimulation'], 'transient');
    expect(requestUri!.path, '/orders/simulate-payment');
    expect(find.text('Order processing'), findsOneWidget);
    expect(find.byIcon(Icons.schedule), findsOneWidget);
    expect(
      find.textContaining('Payment has not been confirmed.'),
      findsOneWidget,
    );
    expect(
      find.textContaining('Follow its status in Order History.'),
      findsOneWidget,
    );
    await tester.pumpWidget(const SizedBox.shrink());
    client.close();
    await cartCubit.close();
  });

  testWidgets('unavailable simulation endpoint keeps the cart', (tester) async {
    final cartCubit = _cartWithDonut();
    final client = MockClient((_) async => http.Response('Not found', 404));
    await tester.pumpWidget(
      BlocProvider.value(
        value: cartCubit,
        child: MaterialApp(home: CartScreen(httpClient: client)),
      ),
    );
    await tester.tap(find.text('Simulate payment failure'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('Unknown payment outcome'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('Place Order'));
    await tester.pumpAndSettle();

    expect(find.text('Order not placed'), findsOneWidget);
    expect(find.textContaining('HTTP 404'), findsOneWidget);
    expect(cartCubit.state.items, hasLength(1));
    await tester.pumpWidget(const SizedBox.shrink());
    client.close();
    await cartCubit.close();
  });

  testWidgets('disabled simulation explains how to enable it', (tester) async {
    final cartCubit = _cartWithDonut();
    final client = MockClient(
      (_) async => http.Response(
        '{"error":"Payment simulation is disabled on this server."}',
        400,
      ),
    );
    await tester.pumpWidget(
      BlocProvider.value(
        value: cartCubit,
        child: MaterialApp(home: CartScreen(httpClient: client)),
      ),
    );
    await tester.tap(find.text('Simulate payment failure'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('Permanent payment failure'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('Place Order'));
    await tester.pumpAndSettle();

    expect(find.text('Order not placed'), findsOneWidget);
    expect(
      find.textContaining('Demo__EnablePaymentSimulation=true'),
      findsOneWidget,
    );
    expect(find.textContaining('Your cart is unchanged.'), findsOneWidget);
    expect(cartCubit.state.items, hasLength(1));
    await tester.pumpWidget(const SizedBox.shrink());
    client.close();
    await cartCubit.close();
  });

  testWidgets('successful order shows confirmation and clears the cart', (
    tester,
  ) async {
    final cartCubit = _cartWithDonut();

    await tester.pumpWidget(
      BlocProvider.value(
        value: cartCubit,
        child: MaterialApp(home: CartScreen(onCheckout: (_) async {})),
      ),
    );

    await tester.tap(find.text('Place Order'));
    await tester.pumpAndSettle();

    expect(find.text('Order confirmed'), findsOneWidget);
    expect(find.text('Continue shopping'), findsOneWidget);
    expect(find.text('Your cart is empty.'), findsOneWidget);
    expect(find.byType(SnackBar), findsNothing);

    await tester.tap(find.text('Continue shopping'));
    await tester.pumpAndSettle();
    expect(find.byType(AlertDialog), findsNothing);

    await cartCubit.close();
  });

  testWidgets('failed order shows an error and keeps the cart unchanged', (
    tester,
  ) async {
    final cartCubit = _cartWithDonut();

    await tester.pumpWidget(
      BlocProvider.value(
        value: cartCubit,
        child: MaterialApp(
          home: CartScreen(
            onCheckout: (_) async => throw Exception('Payment declined'),
          ),
        ),
      ),
    );

    await tester.tap(find.text('Place Order'));
    await tester.pumpAndSettle();

    expect(find.text('Order not placed'), findsOneWidget);
    expect(find.textContaining('Payment declined'), findsOneWidget);
    expect(find.textContaining('Your cart is unchanged.'), findsOneWidget);
    expect(find.text('Test Donut'), findsOneWidget);
    expect(find.text('Back to cart'), findsOneWidget);
    expect(find.byType(SnackBar), findsNothing);

    await tester.tap(find.text('Back to cart'));
    await tester.pumpAndSettle();
    expect(find.byType(AlertDialog), findsNothing);
    expect(find.text('Test Donut'), findsOneWidget);

    await cartCubit.close();
  });
}

CartCubit _cartWithDonut() => CartCubit()
  ..addDonut(
    Donut(
      donutId: 'test-donut',
      picture: '',
      isFilled: true,
      isGlazed: true,
      name: 'Test Donut',
      description: 'A test donut.',
      price: 5,
      discount: 0,
      macros: Macros(calories: null, protein: null, fat: null, carbs: null),
    ),
  );
