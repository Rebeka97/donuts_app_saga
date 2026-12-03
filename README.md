Welcome to the Donut Delivery repository! This is a modern mobile/web application designed for artisanal donut lovers, offering an interactive menu featuring gourmet flavors, detailed descriptions, and precise nutritional macro breakdowns (Protein, Carbs, Fat, and Calories).

<img width="713" height="1321" alt="image" src="https://github.com/user-attachments/assets/bf545d24-d698-4746-a967-e4ad502285e9" />
<br>
<img width="705" height="1161" alt="image" src="https://github.com/user-attachments/assets/4fc90a75-0565-4767-966e-bfa8124ff33e" />

<h2>Features</h2>
- Artisanal Donut Menu: Browse through a curated collection of handcrafted, seasonal, and classic donuts.
<br>
- Detailed Descriptions: Each donut comes with an engaging marketing description highlighting its flavor profile and unique ingredients.
<br>
- Nutritional Macros: Complete transparency with calorie counts and macro nutrient breakdowns (Protein, Carbs, Fat) for every single item.
<br>
- Special Editions: Discover themed collections such as our Halloween Series and upcoming Christmas Edition (featuring adorable miniature gingerbread cookie toppers).
<br>
- Authentication: Sign-in and sign-up UI is present; backend integration is pending.
<br>
- Custom UI Design: Built with a vibrant, playful user interface featuring custom character backgrounds and themes.

<h2>Current Status & Roadmap</h2>
- <b>Phase 1 (Completed):</b>Content creation, UI asset integration, menu cataloging, and macro data schema finalization.
<br>
- <b>Phase 2 (Completed):</b> Core app structure and authentication UI.
<br>
- <b>Phase 3 (In Progress):</b> Shopping cart, checkout, and asynchronous order tracking through a multi-service Saga.

<h2>Tech Stack & Backend</h2>
- Framework: Flutter (Dart)
<br>
- Backend & Services: ASP.NET Core Order, Inventory, and Payment services communicate asynchronously through RabbitMQ and persist service-owned state in SQLite.
<br>
- Design & Assets: Custom UI/UX graphics, Figma-inspired styling
<br>
<br>

<h2>Backend status</h2>
Firebase has been removed. The Flutter app's authentication and catalog
integration is in progress. Local backend setup, RabbitMQ startup, payment
provider test-mode configuration, service ports, and demo authentication
credentials are documented in [backend/README.md](./backend/README.md).
