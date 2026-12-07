import 'dart:async';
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
      if (request.method == 'GET') {
        return http.Response(
          '{"state":5,"failureReason":"Payment declined"}',
          200,
        );
      }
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
    expect(find.text('Order cancelled'), findsOneWidget);
    expect(find.textContaining('Payment declined'), findsOneWidget);
    expect(cartCubit.state.items, isEmpty);
    await tester.pumpWidget(const SizedBox.shrink());
    client.close();
    await cartCubit.close();
  });

  testWidgets('waits for completed saga before showing success', (
    tester,
  ) async {
    final cartCubit = _cartWithDonut();
    var statusRequests = 0;
    final client = MockClient((request) async {
      if (request.method == 'POST') {
        return http.Response('{"orderId":"order-1","state":0}', 202);
      }
      expect(request.url.path, '/orders/order-1');
      statusRequests++;
      return http.Response(
        statusRequests == 1 ? '{"state":1}' : '{"state":3}',
        200,
      );
    });

    await tester.pumpWidget(
      BlocProvider.value(
        value: cartCubit,
        child: MaterialApp(home: CartScreen(httpClient: client)),
      ),
    );
    await tester.tap(find.text('Place Order'));
    await tester.pump();
    await tester.pump();
    expect(find.text('Processing your order...'), findsOneWidget);
    expect(find.text('Order confirmed'), findsNothing);
    expect(cartCubit.state.items, isEmpty);

    await tester.pump(const Duration(seconds: 1));
    await tester.pumpAndSettle();
    expect(statusRequests, 2);
    expect(find.text('Order confirmed'), findsOneWidget);
    expect(find.textContaining('payment were successful'), findsOneWidget);
    await tester.pumpWidget(const SizedBox.shrink());
    client.close();
    await cartCubit.close();
  });

  testWidgets('pending saga times out without claiming success', (
    tester,
  ) async {
    final cartCubit = _cartWithDonut();
    final pendingRequest = Completer<http.Response>();
    var statusRequests = 0;
    final client = MockClient((request) async {
      if (request.method == 'POST') {
        return http.Response('{"orderId":"order-2"}', 202);
      }
      statusRequests++;
      return pendingRequest.future;
    });
    await tester.pumpWidget(
      BlocProvider.value(
        value: cartCubit,
        child: MaterialApp(home: CartScreen(httpClient: client)),
      ),
    );
    await tester.tap(find.text('Place Order'));
    await tester.pump();
    await tester.pump(const Duration(seconds: 15));
    await tester.pumpAndSettle();
    expect(find.text('Order processing'), findsOneWidget);
    expect(
      find.textContaining('Payment has not been confirmed.'),
      findsOneWidget,
    );
    expect(find.text('Order confirmed'), findsNothing);
    expect(cartCubit.state.items, isEmpty);
    pendingRequest.complete(http.Response('{"state":3}', 200));
    await tester.pump();
    expect(statusRequests, 1);
    expect(find.text('Order processing'), findsOneWidget);
    await tester.pumpWidget(const SizedBox.shrink());
    client.close();
    await cartCubit.close();
  });

  testWidgets('unavailable status preserves accepted order as pending', (
    tester,
  ) async {
    final cartCubit = _cartWithDonut();
    final client = MockClient(
      (request) async => request.method == 'POST'
          ? http.Response('{"orderId":"order-3"}', 202)
          : http.Response('Service unavailable', 503),
    );
    await tester.pumpWidget(
      BlocProvider.value(
        value: cartCubit,
        child: MaterialApp(home: CartScreen(httpClient: client)),
      ),
    );
    await tester.tap(find.text('Place Order'));
    await tester.pumpAndSettle();
    expect(find.text('Order processing'), findsOneWidget);
    expect(find.textContaining('HTTP 503'), findsOneWidget);
    expect(find.text('Order not placed'), findsNothing);
    expect(cartCubit.state.items, isEmpty);
    await tester.pumpWidget(const SizedBox.shrink());
    client.close();
    await cartCubit.close();
  });

  testWidgets('connection failure during submission does not claim rejection', (
    tester,
  ) async {
    final cartCubit = _cartWithDonut();
    final client = MockClient(
      (_) async => throw http.ClientException('Connection interrupted'),
    );
    await tester.pumpWidget(
      BlocProvider.value(
        value: cartCubit,
        child: MaterialApp(home: CartScreen(httpClient: client)),
      ),
    );
    await tester.tap(find.text('Place Order'));
    await tester.pumpAndSettle();
    expect(find.text('Order status unknown'), findsOneWidget);
    expect(
      find.textContaining('Check Order History before trying again'),
      findsOneWidget,
    );
    expect(find.text('Order not placed'), findsNothing);
    expect(cartCubit.state.items, hasLength(1));
    await tester.pumpWidget(const SizedBox.shrink());
    client.close();
    await cartCubit.close();
  });

  testWidgets('attention is not shown as a successful order', (tester) async {
    final cartCubit = _cartWithDonut();
    final client = MockClient(
      (request) async => request.method == 'POST'
          ? http.Response('{"orderId":"order-4"}', 202)
          : http.Response(
              '{"state":"NeedsAttention","failureReason":"Unknown"}',
              200,
            ),
    );
    await tester.pumpWidget(
      BlocProvider.value(
        value: cartCubit,
        child: MaterialApp(home: CartScreen(httpClient: client)),
      ),
    );
    await tester.tap(find.text('Place Order'));
    await tester.pumpAndSettle();
    expect(find.text('Order requires review'), findsOneWidget);
    expect(find.textContaining('Unknown'), findsOneWidget);
    expect(find.text('Order confirmed'), findsNothing);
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
