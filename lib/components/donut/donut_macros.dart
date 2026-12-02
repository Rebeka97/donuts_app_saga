import 'package:donut_repository/donut_repository.dart';
import 'package:donuts_app/components/macro.dart';
import 'package:donuts_app/core/constants/app_strings.dart';
import 'package:flutter/material.dart';
import 'package:font_awesome_flutter/font_awesome_flutter.dart';

class DonutMacros extends StatelessWidget {
  final Macros macros;
  static const double _spacing = 10;
  static const double _maxCardWidth = 180;
  static const double _narrowLayoutBreakpoint = 420;

  const DonutMacros({super.key, required this.macros});

  String _grams(int? value, String title) =>
      value == null ? '${AppStrings.notAvailable} $title' : '($value)g $title';

  @override
  Widget build(BuildContext context) {
    final calories = macros.calories;
    final entries = <({String label, FaIconData icon})>[
      (
        label: calories == null
            ? '${AppStrings.notAvailable} ${AppStrings.calories}'
            : '$calories ${AppStrings.calories}',
        icon: FontAwesomeIcons.fire,
      ),
      (
        label: _grams(macros.protein, AppStrings.protein),
        icon: FontAwesomeIcons.dumbbell,
      ),
      (
        label: _grams(macros.carbs, AppStrings.carbs),
        icon: FontAwesomeIcons.breadSlice,
      ),
      (
        label: _grams(macros.fat, AppStrings.fat),
        icon: FontAwesomeIcons.oilWell,
      ),
    ];

    return LayoutBuilder(
      builder: (context, constraints) {
        final columns = constraints.maxWidth < _narrowLayoutBreakpoint ? 2 : 4;
        final cardWidth =
            ((constraints.maxWidth - _spacing * (columns - 1)) / columns)
                .clamp(0.0, _maxCardWidth)
                .toDouble();

        return Wrap(
          alignment: WrapAlignment.spaceBetween,
          spacing: _spacing,
          runSpacing: _spacing,
          children: [
            for (final entry in entries)
              MyMacroWidget(
                label: entry.label,
                icon: entry.icon,
                width: cardWidth,
              ),
          ],
        );
      },
    );
  }
}
