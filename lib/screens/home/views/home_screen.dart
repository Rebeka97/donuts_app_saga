import 'package:donut_repository/donut_repository.dart';
import 'package:donuts_app/components/donut/donut_card.dart';
import 'package:donuts_app/components/max_width_content.dart';
import 'package:donuts_app/core/constants/app_assets.dart';
import 'package:donuts_app/core/constants/app_dimens.dart';
import 'package:donuts_app/core/constants/app_fonts.dart';
import 'package:donuts_app/core/constants/app_strings.dart';
import 'package:donuts_app/screens/auth/blocs/sing_in_bloc/sign_in_bloc.dart';
import 'package:donuts_app/screens/home/blocs/bloc/get_donut_bloc.dart';
import 'package:donuts_app/screens/home/blocs/cart/cart.dart';
import 'package:donuts_app/screens/home/views/cart_screen.dart';
import 'package:donuts_app/screens/home/views/details_screen.dart';
import 'package:flutter/cupertino.dart';
import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';

class HomeScreen extends StatelessWidget {
  const HomeScreen({super.key});

  @override
  Widget build(BuildContext context) {
    final surface = Theme.of(context).colorScheme.surface;

    return Scaffold(
      backgroundColor: surface,
      appBar: AppBar(
        backgroundColor: surface,
        title: Row(
          children: [
            Image.asset(AppAssets.logo, scale: AppDimens.logoScale),
            const SizedBox(width: AppDimens.spaceS),
            const Text(
              AppStrings.brandName,
              style: TextStyle(
                fontFamily: AppFonts.poiretOne,
                fontWeight: FontWeight.w900,
                fontSize: 30,
              ),
            ),
          ],
        ),
        actions: [
          BlocBuilder<CartCubit, CartState>(
            builder: (context, cartState) {
              return IconButton(
                onPressed: () {
                  final cartCubit = context.read<CartCubit>();
                  Navigator.push(
                    context,
                    MaterialPageRoute(
                      builder: (_) => BlocProvider.value(
                        value: cartCubit,
                        child: const CartScreen(),
                      ),
                    ),
                  );
                },
                icon: Badge(
                  isLabelVisible: cartState.totalCount > 0,
                  label: Text('${cartState.totalCount}'),
                  child: const Icon(CupertinoIcons.cart),
                ),
              );
            },
          ),
          IconButton(
            onPressed: () => context.read<SignInBloc>().add(SignOutRequired()),
            icon: const Icon(CupertinoIcons.arrow_right_to_line),
          ),
        ],
      ),
      body: MaxWidthContent(
        child: Padding(
          padding: const EdgeInsets.all(AppDimens.spaceL),
          child: BlocBuilder<GetDonutBloc, GetDonutState>(
            builder: (context, state) => switch (state) {
              GetDonutSuccess() => _DonutGrid(donuts: state.donuts),
              GetDonutFailure() => Center(
                child: SingleChildScrollView(
                  padding: const EdgeInsets.all(24),
                  child: Text(state.message, textAlign: TextAlign.center),
                ),
              ),
              GetDonutLoading() => const Center(
                child: CircularProgressIndicator(),
              ),
              _ => const Center(child: Text(AppStrings.genericError)),
            },
          ),
        ),
      ),
    );
  }
}

class _DonutGrid extends StatelessWidget {
  final List<Donut> donuts;

  const _DonutGrid({required this.donuts});

  @override
  Widget build(BuildContext context) {
    return LayoutBuilder(
      builder: (context, constraints) {
        final columnCount = switch (constraints.maxWidth) {
          < 480 => 1,
          < 600 => 2,
          < 1000 => 3,
          < 1500 => 4,
          _ => 5,
        };

        return GridView.builder(
          padding: const EdgeInsets.only(bottom: AppDimens.spaceS),
          gridDelegate: SliverGridDelegateWithFixedCrossAxisCount(
            crossAxisCount: columnCount,
            mainAxisExtent: 420,
            crossAxisSpacing: AppDimens.gridSpacing,
            mainAxisSpacing: AppDimens.gridSpacing,
          ),
          itemCount: donuts.length,
          itemBuilder: (context, index) {
            final donut = donuts[index];
            return DonutCard(
              donut: donut,
              onAdd: () {
                context.read<CartCubit>().addDonut(donut);
                ScaffoldMessenger.of(context)
                  ..hideCurrentSnackBar()
                  ..showSnackBar(
                    SnackBar(
                      content: Text('${donut.name} added to cart'),
                      duration: const Duration(seconds: 1),
                    ),
                  );
              },
              onTap: () {
                final cartCubit = context.read<CartCubit>();
                Navigator.push(
                  context,
                  MaterialPageRoute(
                    builder: (_) => BlocProvider.value(
                      value: cartCubit,
                      child: DetailsScreen(donut: donut),
                    ),
                  ),
                );
              },
            );
          },
        );
      },
    );
  }
}