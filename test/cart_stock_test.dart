import 'package:donut_repository/donut_repository.dart';
import 'package:donuts_app/components/primary_button.dart';
import 'package:donuts_app/components/donut/donut_card.dart';
import 'package:donuts_app/screens/home/blocs/cart/cart.dart';
import 'package:donuts_app/screens/home/views/cart_screen.dart';
import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:flutter_test/flutter_test.dart';

void main() {
  test('cart rejects quantities above available stock', () async {
    final donut = _donut(availableQuantity: 2);
    final cart = CartCubit();

    expect(cart.addDonut(donut), isTrue);
    expect(cart.addDonut(donut), isTrue);
    expect(cart.addDonut(donut), isFalse);
    expect(cart.updateQuantity(donut.donutId, 3), isFalse);
    expect(cart.state.items.single.quantity, 2);

    await cart.close();
  });

  test('catalog stock updates flag overstocked cart items', () async {
    final donut = _donut(availableQuantity: 3);
    final cart = CartCubit()..addDonut(donut, quantity: 2);

    cart.updateAvailability([_donut(availableQuantity: 1)]);

    expect(cart.state.hasStockIssues, isTrue);
    expect(cart.addDonut(_donut(availableQuantity: 3)), isFalse);
    expect(cart.updateQuantity(donut.donutId, 1), isTrue);
    expect(cart.state.hasStockIssues, isFalse);

    await cart.close();
  });

  testWidgets('cart quantity field accepts edits up to available stock', (
    tester,
  ) async {
    final donut = _donut(availableQuantity: 3);
    final cart = CartCubit()..addDonut(donut);

    await tester.pumpWidget(
      BlocProvider.value(
        value: cart,
        child: MaterialApp(home: CartScreen(onCheckout: (_) async {})),
      ),
    );

    final field = find.byKey(ValueKey('cart-quantity-field-${donut.donutId}'));
    await tester.enterText(field, '3');
    await tester.testTextInput.receiveAction(TextInputAction.done);
    await tester.pump();

    expect(cart.state.items.single.quantity, 3);
    final increaseButton = tester
        .widgetList<IconButton>(find.byType(IconButton))
        .singleWhere((button) => button.tooltip == 'Increase quantity');
    expect(increaseButton.onPressed, isNull);

    await tester.enterText(field, '4');
    await tester.testTextInput.receiveAction(TextInputAction.done);
    await tester.pump();

    expect(cart.state.items.single.quantity, 3);

    cart.updateAvailability([_donut(availableQuantity: 2)]);
    await tester.pump();

    expect(cart.state.hasStockIssues, isTrue);
    expect(
      tester.widget<PrimaryButton>(find.byType(PrimaryButton)).onPressed,
      isNull,
    );

    await tester.enterText(field, '2');
    await tester.testTextInput.receiveAction(TextInputAction.done);
    await tester.pump();

    expect(cart.state.items.single.quantity, 2);
    expect(cart.state.hasStockIssues, isFalse);
    await cart.close();
  });

  testWidgets('sold-out donut is labeled and has no add control', (
    tester,
  ) async {
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(
          body: DonutCard(
            donut: _donut(availableQuantity: 0),
            onTap: () {},
            onAdd: () {},
          ),
        ),
      ),
    );

    expect(find.text('SOLD OUT'), findsOneWidget);
    expect(find.byTooltip('Add to cart'), findsNothing);
  });

  testWidgets('donut card shows remaining stock', (tester) async {
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(
          body: DonutCard(
            donut: _donut(availableQuantity: 90),
            onTap: () {},
            onAdd: () {},
          ),
        ),
      ),
    );

    expect(find.text('90 available'), findsOneWidget);
    expect(find.byTooltip('Add to cart'), findsOneWidget);
  });
}

Donut _donut({required int availableQuantity}) => Donut(
  donutId: 'stock-test-donut',
  picture: '',
  isFilled: false,
  isGlazed: false,
  name: 'Stock Test Donut',
  description: 'A donut for stock tests.',
  price: 5,
  discount: 0,
  availableQuantity: availableQuantity,
  macros: Macros(calories: null, protein: null, fat: null, carbs: null),
);
