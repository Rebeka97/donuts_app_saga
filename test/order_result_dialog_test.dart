import 'package:donuts_app/screens/home/blocs/cart/cart.dart';
import 'package:donuts_app/screens/home/views/cart_screen.dart';
import 'package:donut_repository/donut_repository.dart';
import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:flutter_test/flutter_test.dart';

void main() {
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
