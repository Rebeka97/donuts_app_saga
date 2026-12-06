import 'package:donut_repository/donut_repository.dart';
import 'package:donuts_app/components/donut/donut_macros.dart';
import 'package:donuts_app/components/donut/donut_picture.dart';
import 'package:donuts_app/components/donut/donut_price.dart';
import 'package:donuts_app/components/max_width_content.dart';
import 'package:donuts_app/components/primary_button.dart';
import 'package:donuts_app/core/constants/app_colors.dart';
import 'package:donuts_app/core/constants/app_dimens.dart';
import 'package:donuts_app/core/constants/app_fonts.dart';
import 'package:donuts_app/core/constants/app_strings.dart';
import 'package:donuts_app/screens/home/blocs/cart/cart.dart';
import 'package:donuts_app/screens/home/views/cart_screen.dart';
import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';

class DetailsScreen extends StatelessWidget {
  final Donut donut;

  const DetailsScreen({super.key, required this.donut});

  static const List<BoxShadow> _shadow = [
    BoxShadow(color: AppColors.shadow, offset: Offset(3, 3), blurRadius: 5),
  ];

  @override
  Widget build(BuildContext context) {
    final surface = Theme.of(context).colorScheme.surface;
    final isSoldOut = donut.availableQuantity <= 0;
    final pageWidth = MediaQuery.of(context).size.width
        .clamp(0.0, AppDimens.maxContentWidth)
        .toDouble();
    final width = pageWidth - 2 * AppDimens.pagePadding;
    final imageHeight = width.clamp(220.0, 420.0).toDouble();

    return Scaffold(
      backgroundColor: surface,
      appBar: AppBar(backgroundColor: surface),
      body: MaxWidthContent(
        child: SizedBox(
          width: pageWidth,
          child: SingleChildScrollView(
            child: Padding(
              padding: const EdgeInsets.symmetric(
                horizontal: AppDimens.pagePadding,
                vertical: AppDimens.spaceL,
              ),
              child: Column(
                children: [
                  Container(
                    width: width,
                    height: imageHeight,
                    decoration: BoxDecoration(
                      color: AppColors.cardBackground,
                      borderRadius: BorderRadius.circular(
                        AppDimens.radiusLarge,
                      ),
                      boxShadow: _shadow,
                    ),
                    clipBehavior: Clip.antiAlias,
                    child: DonutPicture(picture: donut.picture),
                  ),
                  const SizedBox(height: AppDimens.spaceXxl),
                  Container(
                    width: width,
                    padding: const EdgeInsets.all(AppDimens.pagePadding),
                    decoration: BoxDecoration(
                      color: AppColors.cardBackground,
                      borderRadius: BorderRadius.circular(
                        AppDimens.radiusLarge,
                      ),
                      boxShadow: _shadow,
                    ),
                    child: Column(
                      children: [
                        Row(
                          mainAxisAlignment: MainAxisAlignment.spaceBetween,
                          children: [
                            Expanded(
                              flex: 2,
                              child: Text(
                                donut.name,
                                style: const TextStyle(
                                  fontFamily: AppFonts.poiretOne,
                                  fontSize: 25,
                                  fontWeight: FontWeight.bold,
                                ),
                              ),
                            ),
                            Expanded(
                              child: Align(
                                alignment: Alignment.centerRight,
                                child: DonutPrice(
                                  price: donut.price,
                                  discount: donut.discount,
                                ),
                              ),
                            ),
                          ],
                        ),
                        const SizedBox(height: AppDimens.spaceM),
                        DonutMacros(macros: donut.macros),
                        const SizedBox(height: AppDimens.spaceHuge),
                        SizedBox(
                          width: double.infinity,
                          height: AppDimens.detailsButtonHeight,
                          child: PrimaryButton(
                            label: isSoldOut ? 'Sold Out' : AppStrings.buyNow,
                            onPressed: isSoldOut
                                ? null
                                : () {
                              final cartCubit = context.read<CartCubit>();
                              final added = cartCubit.addDonut(donut);
                              if (!added) {
                                ScaffoldMessenger.of(context)
                                  ..hideCurrentSnackBar()
                                  ..showSnackBar(
                                    SnackBar(
                                      content: Text(
                                        donut.availableQuantity == 0
                                            ? '${donut.name} is out of stock'
                                            : '${donut.name} has reached its stock limit',
                                      ),
                                    ),
                                  );
                                return;
                              }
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
                            radius: AppDimens.radiusButton,
                            fontSize: 20,
                            backgroundColor: AppColors.pink,
                          ),
                        ),
                      ],
                    ),
                  ),
                ],
              ),
            ),
          ),
        ),
      ),
    );
  }
}