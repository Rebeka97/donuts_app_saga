import 'package:donuts_app/app.dart';
import 'package:donuts_app/components/donut/donut_card.dart';
import 'package:donuts_app/components/donut/donut_macros.dart';
import 'package:donuts_app/components/donut/donut_picture.dart';
import 'package:donuts_app/components/primary_button.dart';
import 'package:donuts_app/core/constants/app_dimens.dart';
import 'package:donuts_app/screens/auth/blocs/sing_in_bloc/sign_in_bloc.dart';
import 'package:donuts_app/screens/home/blocs/bloc/get_donut_bloc.dart';
import 'package:donuts_app/screens/home/blocs/cart/cart.dart';
import 'package:donuts_app/screens/home/views/cart_screen.dart';
import 'package:donuts_app/screens/home/views/home_screen.dart';
import 'package:donut_repository/donut_repository.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:user_repository/user_repository.dart';

class _FakeUserRepository implements UserRepository {
  @override
  Stream<MyUser> get user => Stream.value(MyUser.empty);

  @override
  Future<void> logOut() async {}

  @override
  Future<void> setUserData(MyUser user) async {}

  @override
  Future<void> signIn(String email, String password) async {}

  @override
  Future<MyUser> signUp(MyUser myUser, String password) async => myUser;
}

class _FakeDonutRepository implements DonutRepo {
  @override
  Stream<List<Donut>> getDonuts() => Stream.value(
    List.generate(
      8,
      (index) => Donut(
        donutId: '$index',
        picture: '',
        isFilled: true,
        isGlazed: true,
        name: 'Donut $index',
        description: 'A delicious donut.',
        price: 5.0,
        discount: 0,
        macros: Macros(calories: null, protein: null, fat: null, carbs: null),
      ),
    ),
  );
}

void main() {
  testWidgets('donut macros wrap without invalid flex parent data', (
    WidgetTester tester,
  ) async {
    await tester.pumpWidget(
      MaterialApp(
        home: SizedBox(
          width: 360,
          child: DonutMacros(
            macros: Macros(
              calories: null,
              protein: null,
              fat: null,
              carbs: null,
            ),
          ),
        ),
      ),
    );

    expect(tester.takeException(), isNull);
  });

  testWidgets('loads donut pictures from bundled assets', (
    WidgetTester tester,
  ) async {
    await tester.pumpWidget(
      const MaterialApp(
        home: SizedBox(
          width: 240,
          height: 180,
          child: DonutPicture(picture: 'photos/blood_orange_blaze.png'),
        ),
      ),
    );
    await tester.pumpAndSettle();

    expect(find.byType(Image), findsOneWidget);
    expect(tester.takeException(), isNull);
  });

  testWidgets('shows the welcome screen for unauthenticated users', (
    WidgetTester tester,
  ) async {
    await tester.pumpWidget(
      MainApp(_FakeUserRepository(), donutRepository: _FakeDonutRepository()),
    );
    await tester.pumpAndSettle();

    expect(find.text('Sign In'), findsWidgets);
    expect(find.text('Sign Up'), findsWidgets);
  });

  testWidgets('donut grid adapts its columns to the available width', (
    WidgetTester tester,
  ) async {
    Future<void> pumpHomeAtSize(double width, double height) async {
      tester.view.physicalSize = Size(width, height);
      tester.view.devicePixelRatio = 1;
      await tester.pumpWidget(
        MultiBlocProvider(
          providers: [
            BlocProvider(
              create: (_) =>
                  GetDonutBloc(_FakeDonutRepository())..add(GetDonut()),
            ),
            BlocProvider(create: (_) => SignInBloc(_FakeUserRepository())),
            BlocProvider(create: (_) => CartCubit()),
          ],
          child: const MaterialApp(home: HomeScreen()),
        ),
      );
      await tester.pumpAndSettle();
    }

    await pumpHomeAtSize(320, 900);
    expect(tester.takeException(), isNull);
    final mobileCards = tester.widgetList<DonutCard>(find.byType(DonutCard));
    expect(mobileCards.length, greaterThan(1));
    final firstMobileCard = tester.getTopLeft(find.byType(DonutCard).first);
    final secondMobileCard = tester.getTopLeft(find.byType(DonutCard).at(1));
    expect(secondMobileCard.dy, greaterThan(firstMobileCard.dy));

    await pumpHomeAtSize(1235, 730);
    expect(tester.takeException(), isNull);
    final firstDesktopCard = tester.getTopLeft(find.byType(DonutCard).first);
    final secondDesktopCard = tester.getTopLeft(find.byType(DonutCard).at(1));
    final fourthDesktopCard = tester.getTopLeft(find.byType(DonutCard).at(3));
    final fifthDesktopCard = tester.getTopLeft(find.byType(DonutCard).at(4));
    final desktopCardSize = tester.getSize(find.byType(DonutCard).first);
    expect(secondDesktopCard.dx, greaterThan(firstDesktopCard.dx));
    expect(fourthDesktopCard.dx, greaterThan(secondDesktopCard.dx));
    expect(fourthDesktopCard.dy, firstDesktopCard.dy);
    expect(fifthDesktopCard.dy, greaterThan(firstDesktopCard.dy));
    expect(desktopCardSize.width, closeTo(255, 1));
    expect(desktopCardSize.height, 420);

    await tester.drag(find.byType(GridView), const Offset(0, -1000));
    await tester.pumpAndSettle();
    final gridRect = tester.getRect(find.byType(GridView));
    final lastCardRect = tester.getRect(find.byType(DonutCard).last);
    expect(gridRect.bottom - lastCardRect.bottom, closeTo(8, 1));

    await pumpHomeAtSize(648, 900);
    expect(tester.takeException(), isNull);
    final firstTabletCard = tester.getTopLeft(find.byType(DonutCard).first);
    final thirdTabletCard = tester.getTopLeft(find.byType(DonutCard).at(2));
    final fourthTabletCard = tester.getTopLeft(find.byType(DonutCard).at(3));
    expect(thirdTabletCard.dx, greaterThan(firstTabletCard.dx));
    expect(thirdTabletCard.dy, firstTabletCard.dy);
    expect(fourthTabletCard.dy, greaterThan(firstTabletCard.dy));

    await pumpHomeAtSize(1920, 900);
    expect(tester.takeException(), isNull);
    expect(tester.getSize(find.byType(DonutCard).first).width, closeTo(255, 1));

    addTearDown(tester.view.resetPhysicalSize);
    addTearDown(tester.view.resetDevicePixelRatio);
  });

  testWidgets('cart content is centered and width-capped on large screens', (
    WidgetTester tester,
  ) async {
    tester.view.physicalSize = const Size(1920, 1080);
    tester.view.devicePixelRatio = 1;
    final cartCubit = CartCubit()
      ..addDonut(
        Donut(
          donutId: 'test-donut',
          picture: '',
          isFilled: true,
          isGlazed: true,
          name: 'Test Donut',
          description: 'A delicious donut.',
          price: 5,
          discount: 0,
          macros: Macros(calories: null, protein: null, fat: null, carbs: null),
        ),
      );

    await tester.pumpWidget(
      BlocProvider.value(
        value: cartCubit,
        child: const MaterialApp(home: CartScreen()),
      ),
    );
    await tester.pumpAndSettle();

    final listRect = tester.getRect(find.byType(ListView));
    final footerRect = tester.getRect(
      find.byKey(const ValueKey('cart-summary-footer')),
    );
    final orderButtonRect = tester.getRect(find.byType(PrimaryButton));
    expect(listRect.width, AppDimens.maxContentWidth);
    expect(listRect.center.dx, 960);
    expect(footerRect.width, 1920);
    expect(orderButtonRect.width, lessThan(AppDimens.maxContentWidth));
    expect(orderButtonRect.center.dx, 960);

    await tester.tap(find.byTooltip('Remove item'));
    await tester.pumpAndSettle();
    expect(find.text('Your cart is empty.'), findsOneWidget);

    addTearDown(cartCubit.close);
    addTearDown(tester.view.resetPhysicalSize);
    addTearDown(tester.view.resetDevicePixelRatio);
  });
}
